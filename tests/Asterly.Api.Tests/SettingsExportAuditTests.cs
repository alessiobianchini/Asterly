using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Asterly.Api.Data;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Asterly.Api.Tests;

/// <summary>
/// Issue 1063: a settings export hands back the whole bundle, decrypted credentials included when
/// includeSecrets=true, so it has to leave the same kind of trace as the actions around it. Before the fix the
/// export handler returned Results.Ok(bundle) with no AuditLog.Create at all, while the import handler wrote
/// settings.imported.
/// </summary>
public class SettingsExportAuditTests : IAsyncDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"asterly-export-audit-{Guid.NewGuid():N}.db");
    private readonly WebApplicationFactory<Program> _factory;

    public SettingsExportAuditTests()
    {
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.UseSetting("ConnectionStrings:DefaultConnection", $"Data Source={_dbPath}"));
    }

    private HttpClient Client() => _factory.CreateAuthenticatedClient(); // boots the host and the schema

    private async Task<List<AuditEntry>> EntriesAsync(string action)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
        return await db.AuditEntries.AsNoTracking()
            .Where(a => a.Action == action)
            .ToListAsync();
    }

    // Opaque on purpose: no sk-/ghp_/AKIA shape, so a leak could only be caught by the entry being written
    // without key material, not by SecretRedactor's pattern rules.
    private static string OpaqueSecret() =>
        Convert.ToHexString(Enumerable.Range(0, 20).Select(i => (byte)Random.Shared.Next(256)).ToArray());

    // Two endpoints (one holding the credential) plus a bot on top of whatever DbSeeder puts in a fresh database.
    // The entry is then checked against the counts the exported bundle itself reports, so the seed set cannot drift.
    private async Task<string> SeedExportableRowsAsync(HttpClient client)
    {
        var secret = OpaqueSecret();
        foreach (var (name, port) in new[] { ("export-audit-endpoint-a", 5081), ("export-audit-endpoint-b", 5082) })
        {
            var created = await client.PostAsJsonAsync("/api/endpoints/", new
            {
                name,
                baseUrl = $"http://127.0.0.1:{port}/v1",
                apiKey = name.EndsWith("-a") ? secret : null,
            });
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        }

        var bot = await client.PostAsJsonAsync("/api/bots", new { name = "export-audit-bot" });
        Assert.Equal(HttpStatusCode.Created, bot.StatusCode);

        return secret;
    }

    /// <summary>AC1: the export writes exactly one entry, naming the flag and the counts, for both flag values.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SettingsExport_WritesOneAuditEntry_NamingFlagAndCounts(bool includeSecrets)
    {
        using var client = Client();
        var secret = await SeedExportableRowsAsync(client);

        var response = await client.GetAsync($"/api/settings/export?includeSecrets={includeSecrets.ToString().ToLowerInvariant()}");
        response.EnsureSuccessStatusCode();
        // The counts are read back from the bundle rather than hardcoded: DbSeeder seeds an endpoint and the
        // built-in bots into every fresh database, so only the exported bundle says how many rows there are.
        var bundle = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

        var entry = Assert.Single(await EntriesAsync("settings.exported"));
        Assert.Equal("settings", entry.Target);
        Assert.Equal("exported", entry.Outcome);
        Assert.NotNull(entry.Detail);
        Assert.Contains($"includeSecrets: {(includeSecrets ? "true" : "false")}", entry.Detail, StringComparison.Ordinal);
        Assert.Contains($"endpoints: {bundle.GetProperty("endpoints").GetArrayLength()}", entry.Detail, StringComparison.Ordinal);
        Assert.Contains($"plugins: {bundle.GetProperty("plugins").GetArrayLength()}", entry.Detail, StringComparison.Ordinal);
        Assert.Contains($"bots: {bundle.GetProperty("bots").GetArrayLength()}", entry.Detail, StringComparison.Ordinal);

        // AC1 tail: the entry records that a credential left the machine, never the credential itself.
        Assert.DoesNotContain(secret, entry.Detail, StringComparison.Ordinal);
    }

    /// <summary>
    /// The export names the device that read the bundle. Attribution is not done in the handler: the
    /// DeviceAttributionInterceptor stamps DeviceLabel on every entry saved in a device-credential request, so a
    /// device export must carry its label and the owner's must not.
    /// </summary>
    [Fact]
    public async Task SettingsExport_WithADeviceToken_CarriesThatDeviceLabel()
    {
        const string label = "export-audit-laptop";
        using var owner = Client();
        var minted = await owner.PostAsJsonAsync("/api/system/access-tokens", new { label });
        minted.EnsureSuccessStatusCode();
        var deviceToken = (await minted.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString()!;

        using var device = _factory.CreateClient();
        device.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", deviceToken);
        (await device.GetAsync("/api/settings/export")).EnsureSuccessStatusCode();

        var entry = Assert.Single(await EntriesAsync("settings.exported"));
        Assert.Equal(label, entry.DeviceLabel);
    }

    /// <summary>AC3: an export and an import in one session stay two distinguishable entries.</summary>
    [Fact]
    public async Task ExportThenImport_InOneSession_LeavesTwoDistinguishableEntries()
    {
        using var client = Client();
        await SeedExportableRowsAsync(client);

        var bundle = await client.GetFromJsonAsync<JsonElement>("/api/settings/export");
        var imported = await client.PostAsJsonAsync("/api/settings/import", new { mode = "merge", bundle });
        imported.EnsureSuccessStatusCode();

        var exported = await EntriesAsync("settings.exported");
        var imports = await EntriesAsync("settings.imported");

        Assert.Single(exported);
        Assert.Single(imports);
        Assert.NotEqual(exported[0].Action, imports[0].Action);
        // Both target "settings", so the action and the detail shape are what tell the read from the write.
        Assert.Equal("settings", exported[0].Target);
        Assert.Contains("includeSecrets", exported[0].Detail, StringComparison.Ordinal);
        Assert.DoesNotContain("includeSecrets", imports[0].Detail, StringComparison.Ordinal);
        Assert.Contains("mode: merge", imports[0].Detail, StringComparison.Ordinal);
        Assert.Contains($"endpoints: {bundle.GetProperty("endpoints").GetArrayLength()}", exported[0].Detail, StringComparison.Ordinal);
    }

    public async ValueTask DisposeAsync()
    {
        _factory.Dispose();
        foreach (var path in new[] { _dbPath, _dbPath + "-wal", _dbPath + "-shm" })
        {
            try { File.Delete(path); } catch (IOException) { }
        }

        await Task.CompletedTask;
    }
}
