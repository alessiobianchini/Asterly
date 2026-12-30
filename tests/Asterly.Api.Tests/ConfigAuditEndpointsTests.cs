using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Asterly.Api.Data;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Asterly.Api.Tests;

/// <summary>
/// Issue 583: every successful create/update/delete on a bot, plugin, LLM endpoint or the app settings must leave
/// exactly one audit entry behind, ApprovalPolicy must be recorded with its old and new value, and no credential
/// may reach the log even when it has no recognisable shape.
/// </summary>
public class ConfigAuditEndpointsTests : IAsyncDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"asterly-config-audit-{Guid.NewGuid():N}.db");
    private readonly WebApplicationFactory<Program> _factory;

    public ConfigAuditEndpointsTests()
    {
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.UseSetting("ConnectionStrings:DefaultConnection", $"Data Source={_dbPath}"));
    }

    private HttpClient Client() => _factory.CreateAuthenticatedClient(); // boots the host and the schema

    private static JsonElement Body(HttpResponseMessage response)
    {
        response.EnsureSuccessStatusCode();
        return JsonDocument.Parse(response.Content.ReadAsStringAsync().Result).RootElement.Clone();
    }

    private async Task<List<AuditEntry>> EntriesAsync(string action)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
        return await db.AuditEntries.AsNoTracking()
            .Where(a => a.Action == action)
            .OrderBy(a => a.CreatedAt)
            .ToListAsync();
    }

    // An opaque credential: no sk-/ghp_/AKIA shape, so SecretRedactor's pattern rules cannot catch it by luck.
    private static string OpaqueSecret() =>
        Convert.ToHexString(Enumerable.Range(0, 20).Select(i => (byte)Random.Shared.Next(256)).ToArray());

    // --- AC 1: one entry per mutating request, on each surface -------------------------------

    [Fact]
    public async Task BotCreate_WritesExactlyOneAuditEntry()
    {
        using var client = Client();

        var response = await client.PostAsJsonAsync("/api/bots", new { name = "audited-bot", roleDescription = "r" });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var entries = await EntriesAsync("bot.created");
        Assert.Single(entries);
        Assert.Equal("audited-bot", entries[0].Target);
        Assert.Equal("created", entries[0].Outcome);
    }

    [Fact]
    public async Task BotUpdateThatChangesNothing_StillWritesOneEntrySayingSo()
    {
        using var client = Client();
        var created = Body(await client.PostAsJsonAsync("/api/bots", new { name = "quiet-bot", roleDescription = "same" }));

        // Same values back: a no-op PUT is still a request somebody made, so it is recorded.
        var response = await client.PutAsJsonAsync($"/api/bots/{created.GetProperty("id").GetGuid()}", new
        {
            name = "quiet-bot",
            roleDescription = "same",
            approvalPolicy = created.GetProperty("approvalPolicy").GetString(),
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var entries = await EntriesAsync("bot.updated");
        Assert.Single(entries);
        Assert.Equal("no fields changed", entries[0].Detail);
    }

    [Fact]
    public async Task BotDelete_WritesOneEntryNamingWhatWasRemoved()
    {
        using var client = Client();
        var created = Body(await client.PostAsJsonAsync("/api/bots", new { name = "doomed-bot" }));

        var response = await client.DeleteAsync($"/api/bots/{created.GetProperty("id").GetGuid()}");

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        var entries = await EntriesAsync("bot.deleted");
        Assert.Single(entries);
        Assert.Equal("deleted", entries[0].Outcome);
        Assert.Contains("Name: \"doomed-bot\" -> (none)", entries[0].Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PluginAndEndpointCreate_EachLeaveExactlyOneEntry()
    {
        using var client = Client();

        Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync("/api/plugins",
            new { name = "audited-plugin", kind = "mcp" })).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync("/api/endpoints/",
            new { name = "audited-endpoint", baseUrl = "http://127.0.0.1:5050/v1", modelId = "gpt-test" })).StatusCode);

        Assert.Single(await EntriesAsync("plugin.created"));
        Assert.Single(await EntriesAsync("endpoint.created"));
    }

    [Fact]
    public async Task AppSettingsUpdate_WritesOneEntryWithTheNewValue()
    {
        using var client = Client();

        // The first write creates the row, so it has no old value; the second is the change AC 1 is about.
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync("/api/app-settings",
            new { keepAwakeEnabled = false })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync("/api/app-settings",
            new { keepAwakeEnabled = true })).StatusCode);

        var entries = await EntriesAsync("appsettings.updated");
        Assert.Equal(2, entries.Count); // one entry per mutating request
        Assert.Contains("Value: (none) -> \"false\"", entries[0].Detail, StringComparison.Ordinal);
        Assert.Contains("Value: \"false\" -> \"true\"", entries[1].Detail, StringComparison.Ordinal);
    }

    // --- AC 2: ApprovalPolicy records old and new value ----------------------------------------

    [Fact]
    public async Task BotApprovalPolicyChange_RecordsOldAndNewValues()
    {
        using var client = Client();
        var created = Body(await client.PostAsJsonAsync("/api/bots", new { name = "policy-bot" }));
        Assert.Equal("CriticalOnly", created.GetProperty("approvalPolicy").GetString()); // the stored default

        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync($"/api/bots/{created.GetProperty("id").GetGuid()}", new
        {
            name = "policy-bot",
            approvalPolicy = "None",
        })).StatusCode);

        var entries = await EntriesAsync("bot.updated");
        Assert.Single(entries);
        Assert.Contains("ApprovalPolicy: \"CriticalOnly\" -> \"None\"", entries[0].Detail, StringComparison.Ordinal);
    }

    // --- AC 3: no secret lands in an entry, even an opaque one -------------------------------

    [Fact]
    public async Task OpaqueCredentialInAPluginCommandLine_NeverReachesTheAuditLog()
    {
        var secret = OpaqueSecret();
        using var client = Client();

        Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync("/api/plugins", new
        {
            name = "secret-carrying-plugin",
            kind = "mcp",
            endpointOrCommand = $"node server.js --credential={secret}",
        })).StatusCode);

        var entries = await EntriesAsync("plugin.created");
        Assert.Single(entries);
        Assert.DoesNotContain(secret, entries[0].Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OpaqueCredentialInAnEndpointBaseUrl_NeverReachesTheAuditLog()
    {
        var secret = OpaqueSecret();
        using var client = Client();

        Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync("/api/endpoints/", new
        {
            name = "credbase-endpoint",
            baseUrl = $"http://127.0.0.1:5055/v1?code={secret}",
        })).StatusCode);

        var entries = await EntriesAsync("endpoint.created");
        Assert.Single(entries);
        Assert.DoesNotContain(secret, entries[0].Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BotApiKeyOverrideIsNamedButNeverValued()
    {
        var secret = OpaqueSecret();
        using var client = Client();
        var created = Body(await client.PostAsJsonAsync("/api/bots", new { name = "keyed-bot" }));

        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync($"/api/bots/{created.GetProperty("id").GetGuid()}", new
        {
            name = "keyed-bot",
            apiKeyOverride = secret,
            approvalPolicy = created.GetProperty("approvalPolicy").GetString(),
        })).StatusCode);

        var entries = await EntriesAsync("bot.updated");
        Assert.Single(entries);
        Assert.DoesNotContain(secret, entries[0].Detail, StringComparison.Ordinal);
        Assert.Contains("ApiKeyOverride: set", entries[0].Detail, StringComparison.Ordinal);
    }

    // --- Finding F1: the default-flag cascade must be visible ------------------------------------

    [Fact]
    public async Task MakingAnotherEndpointDefault_AuditsTheEndpointThatStoppedBeingDefault()
    {
        using var client = Client();
        Body(await client.PostAsJsonAsync("/api/endpoints/", new
        {
            name = "old-default",
            baseUrl = "http://127.0.0.1:5051/v1",
            isDefault = true,
        }));

        // ClearExistingDefaultsAsync flips IsDefault on this row; without an entry for it the question
        // "which endpoint silently stopped being the default" cannot be answered from the log.
        Body(await client.PostAsJsonAsync("/api/endpoints/", new
        {
            name = "new-default",
            baseUrl = "http://127.0.0.1:5052/v1",
            isDefault = true,
        }));

        // The demotion is a change to an existing row, so it belongs under endpoint.updated.
        var all = await EntriesAsync("endpoint.updated");
        Assert.Contains(all, e => e.Target == "old-default"
            && e.Detail!.Contains("IsDefault: \"true\" -> \"false\"", StringComparison.Ordinal));
    }

    // --- AC 4: the docs list what is now audited ----------------------------------------------

    [Fact]
    public void SecurityDocListsTheConfigActionsItAudits()
    {
        var doc = DocFile("architecture-security.md");

        foreach (var action in new[]
        {
            "bot.created", "bot.updated", "bot.deleted",
            "plugin.created", "plugin.updated", "plugin.deleted",
            "endpoint.created", "endpoint.updated", "endpoint.deleted",
            "appsettings.updated", "settings.imported", "settings.exported",
        })
        {
            Assert.Contains(action, doc, StringComparison.Ordinal);
        }
    }

    private static string DocFile(string name)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "docs", name)))
        {
            dir = dir.Parent;
        }

        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine(dir!.FullName, "docs", name));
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
