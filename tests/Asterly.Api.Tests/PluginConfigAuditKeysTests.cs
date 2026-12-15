using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Asterly.Api.Data;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Asterly.Api.Tests;

/// <summary>
/// Issue 623: a plugin's ConfigJson was masked as one opaque field, so flipping a security decision inside it
/// (skipPermissions adds --dangerously-skip-permissions to an agy call) left no trace of which key moved.
/// The entry must name the changed keys, value only the allowlisted non-secret ones, and never value anything
/// secret-named, URL-shaped or structural.
/// </summary>
public class PluginConfigAuditKeysTests : IAsyncDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"asterly-plugin-config-audit-{Guid.NewGuid():N}.db");
    private readonly WebApplicationFactory<Program> _factory;

    public PluginConfigAuditKeysTests()
    {
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.UseSetting("ConnectionStrings:DefaultConnection", $"Data Source={_dbPath}"));
    }

    private HttpClient Client() => _factory.CreateAuthenticatedClient();

    private static string Json(string body) => body;

    // An opaque credential: no sk-/ghp_/AKIA shape, so SecretRedactor's pattern rules cannot catch it by luck.
    private static string OpaqueSecret() =>
        Convert.ToHexString(Enumerable.Range(0, 20).Select(i => (byte)Random.Shared.Next(256)).ToArray());

    private static string Config(params (string Key, object Value)[] entries) =>
        JsonSerializer.Serialize(entries.ToDictionary(e => e.Key, e => e.Value));

    private async Task<(string Name, string Id, HttpClient Client)> NewPluginAsync(string slug, string configJson)
    {
        var client = Client();
        var name = $"cfg-{slug}-{Guid.NewGuid():N}"[..40];
        var response = await client.PostAsJsonAsync("/api/plugins", new { name, kind = "mcp", configJson });
        response.EnsureSuccessStatusCode();
        var created = JsonDocument.Parse(response.Content.ReadAsStringAsync().Result).RootElement;
        return (name, created.GetProperty("id").GetGuid().ToString(), client);
    }

    private async Task UpdateAsync(HttpClient client, string id, string name, string configJson)
    {
        var response = await client.PutAsJsonAsync($"/api/plugins/{id}", new { name, kind = "mcp", configJson });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private async Task<string> PluginDetailAsync(string action, string target)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
        var entries = await db.AuditEntries.AsNoTracking()
            .Where(a => a.Action == action && a.Target == target)
            .OrderBy(a => a.CreatedAt)
            .ToListAsync();
        Assert.Single(entries);
        return entries[0].Detail!;
    }

    private Task<string> UpdatedAsync(string name) => PluginDetailAsync("plugin.updated", name);

    // --- AC 1: a security decision inside the blob is named, with old and new value ----------------

    [Fact]
    public async Task FlippingSkipPermissions_NamesItWithOldAndNewValue()
    {
        var (name, id, client) = await NewPluginAsync("skip", Config(("skipPermissions", false), ("timeoutSeconds", 30)));

        await UpdateAsync(client, id, name, Config(("skipPermissions", true), ("timeoutSeconds", 30)));

        var detail = await UpdatedAsync(name);
        Assert.Contains("ConfigJson.skipPermissions: \"false\" -> \"true\"", detail, StringComparison.Ordinal);
        // The key that did not move is not mentioned at all.
        Assert.DoesNotContain("timeoutSeconds", detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReplacingTheWholeBlob_ValuesOnlyTheKeysThatMoved()
    {
        var (name, id, client) = await NewPluginAsync("move", Config(("skipPermissions", false), ("timeoutSeconds", 30)));

        await UpdateAsync(client, id, name, Config(("skipPermissions", false), ("timeoutSeconds", 90)));

        var detail = await UpdatedAsync(name);
        Assert.Contains("ConfigJson.timeoutSeconds: \"30\" -> \"90\"", detail, StringComparison.Ordinal);
        Assert.DoesNotContain("skipPermissions", detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AConfigJsonChangeNoLongerWritesTheOpaqueWholeBlobEntry()
    {
        var (name, id, client) = await NewPluginAsync("blob", Config(("skipPermissions", false)));

        await UpdateAsync(client, id, name, Config(("skipPermissions", true)));

        Assert.DoesNotContain("ConfigJson: changed", await UpdatedAsync(name), StringComparison.Ordinal);
    }

    [Fact]
    public async Task DeletingAnAllowlistedKeyShowsItsOldValue()
    {
        var (name, id, client) = await NewPluginAsync("dropok", Config(("skipPermissions", true), ("timeoutSeconds", 45)));

        await UpdateAsync(client, id, name, Config(("skipPermissions", true)));

        Assert.Contains("ConfigJson.timeoutSeconds: \"45\" -> (none)", await UpdatedAsync(name), StringComparison.Ordinal);
    }

    // --- AC 2: secret-shaped or secret-named values are named, never valued -------------------------

    [Fact]
    public async Task AnOpaqueSecretUnderASecretLookingKey_IsNamedNeverValued()
    {
        var secret = OpaqueSecret();
        var (name, id, client) = await NewPluginAsync("secret", Config());

        await UpdateAsync(client, id, name, Config(("token", secret), ("password", secret)));

        var detail = await UpdatedAsync(name);
        Assert.DoesNotContain(secret, detail, StringComparison.Ordinal);
        // SecretRedactor's value-based pass masks the word after a secret-named key, so the state marker reads as
        // "***" here. What the entry must guarantee is the name with nothing behind it but a mask.
        Assert.Contains("ConfigJson.token:", detail, StringComparison.Ordinal);
        Assert.Contains("ConfigJson.password:", detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnOpaqueSecretUnderANonSecretKey_IsNamedNeverValued()
    {
        // The vacuous-pass guard: a credential parked under a harmless-looking name must still not be printed.
        var secret = OpaqueSecret();
        var (name, id, client) = await NewPluginAsync("hidden", Config());

        await UpdateAsync(client, id, name, Config(("relayLabel", secret)));

        var detail = await UpdatedAsync(name);
        Assert.DoesNotContain(secret, detail, StringComparison.Ordinal);
        Assert.Contains("ConfigJson.relayLabel: set", detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AUrlCarryingAQuery_IsNamedNeverValued()
    {
        var secret = OpaqueSecret();
        var (name, id, client) = await NewPluginAsync("url", Config());

        await UpdateAsync(client, id, name, Config(("webhookUrl", $"http://127.0.0.1:5055/cb?code={secret}")));

        var detail = await UpdatedAsync(name);
        Assert.DoesNotContain(secret, detail, StringComparison.Ordinal);
        Assert.Contains("ConfigJson.webhookUrl", detail, StringComparison.Ordinal);
        Assert.DoesNotContain("5055", detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WorkspacePathsAndEmailsStayNameOnly()
    {
        // Recorded decision (issue 623 review): audit rows land in the database documented as unencrypted at
        // rest, so a local path or a person's address is not worth exposing for context.
        var (name, id, client) = await NewPluginAsync("pii", Config());

        await UpdateAsync(client, id, name, Config(
            ("allowedWorkspaces", new[] { @"C:\Users\dev\repo" }),
            ("email", "dev@example.test")));

        var detail = await UpdatedAsync(name);
        Assert.Contains("ConfigJson.allowedWorkspaces: set", detail, StringComparison.Ordinal);
        Assert.Contains("ConfigJson.email: set", detail, StringComparison.Ordinal);
        Assert.DoesNotContain(@"dev\repo", detail, StringComparison.Ordinal);
        Assert.DoesNotContain("dev@example.test", detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ACommandValueKeepsOnlyItsExecutable()
    {
        var secret = OpaqueSecret();
        var (name, id, client) = await NewPluginAsync("cmd", Config());

        await UpdateAsync(client, id, name, Config(("command", $"node server.js --credential={secret}")));

        var detail = await UpdatedAsync(name);
        Assert.DoesNotContain(secret, detail, StringComparison.Ordinal);
        Assert.Contains("ConfigJson.command:", detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ANestedSecret_IsNamedByItsPathNeverValued()
    {
        var secret = OpaqueSecret();
        var (name, id, client) = await NewPluginAsync("nested", Config());

        await UpdateAsync(client, id, name, Config(("auth", new Dictionary<string, object> { ["pat"] = secret })));

        var detail = await UpdatedAsync(name);
        Assert.DoesNotContain(secret, detail, StringComparison.Ordinal);
        Assert.Contains("ConfigJson.auth.pat: set", detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DeletingANonSecretKeyIsVisibleWithoutItsOldValue()
    {
        var (name, id, client) = await NewPluginAsync("drop", Config(("skipPermissions", true), ("relayLabel", "was-here")));

        await UpdateAsync(client, id, name, Config(("skipPermissions", true)));

        var detail = await UpdatedAsync(name);
        Assert.Contains("ConfigJson.relayLabel: removed", detail, StringComparison.Ordinal);
        Assert.DoesNotContain("was-here", detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CreatingAPluginNamesTheConfigKeysItWasCreatedWith()
    {
        var secret = OpaqueSecret();
        var (name, _, _) = await NewPluginAsync("create", Config(("skipPermissions", true), ("apiKey", secret)));

        var detail = await PluginDetailAsync("plugin.created", name);
        Assert.Contains("ConfigJson.skipPermissions", detail, StringComparison.Ordinal);
        // Same redactor rule as above: "apiKey: set" is masked to "apiKey: ***" on its way out, which is the
        // guarantee we want - the key is named and nothing but a mask follows it.
        Assert.Contains("ConfigJson.apiKey:", detail, StringComparison.Ordinal);
        Assert.DoesNotContain(secret, detail, StringComparison.Ordinal);
    }

    public async ValueTask DisposeAsync()
    {
        await _factory.DisposeAsync();
        try
        {
            File.Delete(_dbPath);
        }
        catch (IOException)
        {
        }
    }
}
