using System.Net;
using System.Text.Json;
using Asterly.Api.Data;
using Asterly.Api.Orchestration;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Asterly.Api.Tests;

/// <summary>
/// #609: a tool.call entry must name the plugin that provided the tool, and a read-only summary must group
/// usage per plugin and per bot. The summary contract these tests pin is
/// GET /api/audit/plugin-usage?roomId=&amp;from=&amp;to= returning
/// { "byPlugin": [ { "name", "calls", "failures", "lastUsedAt" } ], "byBot": [ ... same ... ] }.
/// </summary>
public class PluginUsageAuditTests : IAsyncDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"asterly-plugin-usage-{Guid.NewGuid():N}.db");
    private readonly WebApplicationFactory<Program> _factory;

    public PluginUsageAuditTests()
    {
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.UseSetting("ConnectionStrings:DefaultConnection", $"Data Source={_dbPath}"));
    }

    private async Task SeedAsync(params AuditEntry[] entries)
    {
        using var client = _factory.CreateAuthenticatedClient(); // boots the host and the schema
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
        db.AuditEntries.RemoveRange(db.AuditEntries);
        db.AuditEntries.AddRange(entries);
        await db.SaveChangesAsync();
    }

    /// <summary>Seeds a live plugin so the usage endpoint can resolve ids and rename aliases (#808).</summary>
    private async Task SeedPluginAsync(Guid id, string name)
    {
        using var client = _factory.CreateAuthenticatedClient();
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
        db.PluginRegistryEntries.RemoveRange(db.PluginRegistryEntries);
        db.PluginRegistryEntries.Add(new PluginRegistryEntry
        {
            Id = id,
            Name = name,
            Kind = "mcp",
            EndpointOrCommand = "https://example.invalid/sse",
            ConfigJson = "{}",
        });
        await db.SaveChangesAsync();
    }

    private static AuditEntry ToolCall(
        string plugin,
        string bot,
        string tool,
        string outcome,
        DateTimeOffset at,
        Guid? roomId = null,
        Guid? pluginId = null) => new()
    {
        Id = Guid.NewGuid(),
        CreatedAt = at,
        Action = "tool.call",
        ChatRoomId = roomId,
        BotName = bot,
        Target = tool,
        Outcome = outcome,
        Detail = AuditLog.ToolCallDetail(
            plugin == "unknown" ? null : plugin,
            new Dictionary<string, object?> { ["q"] = tool },
            pluginId)
    };

    [Fact]
    public async Task PluginUsage_TwoBotsTwoPlugins_CountsCallsFailuresAndLastUsed()
    {
        var t0 = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
        await SeedAsync(
            ToolCall("writer", "BotA", "github_create_issue", "done", t0),
            ToolCall("writer", "BotA", "github_create_issue", "failed: boom", t0.AddHours(1)),
            ToolCall("writer", "BotB", "github_create_issue", "done", t0.AddHours(2)),
            ToolCall("search", "BotB", "jira_search", "done", t0.AddHours(3)));

        using var client = _factory.CreateAuthenticatedClient();
        using var response = await client.GetAsync("/api/audit/plugin-usage");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var root = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

        var plugins = Group(root, "byPlugin");
        var writer = Assert.Single(plugins, p => Name(p) == "writer");
        Assert.Equal(3, Prop(writer, "calls"));
        Assert.Equal(1, Prop(writer, "failures"));
        Assert.Equal(t0.AddHours(2), PropAt(writer, "lastUsedAt"));

        var search = Assert.Single(plugins, p => Name(p) == "search");
        Assert.Equal(1, Prop(search, "calls"));
        Assert.Equal(0, Prop(search, "failures"));

        var bots = Group(root, "byBot");
        var botA = Assert.Single(bots, b => Name(b) == "BotA");
        Assert.Equal(2, Prop(botA, "calls"));
        Assert.Equal(1, Prop(botA, "failures"));
        var botB = Assert.Single(bots, b => Name(b) == "BotB");
        Assert.Equal(2, Prop(botB, "calls"));
        Assert.Equal(0, Prop(botB, "failures"));
    }

    [Fact]
    public async Task PluginUsage_LegacyEntryWithoutPlugin_IsGroupedAsUnknown()
    {
        // Entries written before #609 carry only the redacted arguments in detail, with no plugin key.
        var legacy = new AuditEntry
        {
            Id = Guid.NewGuid(),
            CreatedAt = DateTimeOffset.UtcNow,
            Action = "tool.call",
            BotName = "BotA",
            Target = "room_read_file",
            Outcome = "done",
            Detail = """{"path":"notes.md"}"""
        };
        var truncated = new AuditEntry
        {
            Id = Guid.NewGuid(),
            CreatedAt = DateTimeOffset.UtcNow,
            Action = "tool.call",
            BotName = "BotA",
            Target = "terminal_exec",
            Outcome = "done",
            Detail = "{\"plugin\":\"cli-agent\",\"args\":\"" + new string('x', 3000)
        };
        await SeedAsync(legacy, truncated);

        using var client = _factory.CreateAuthenticatedClient();
        using var response = await client.GetAsync("/api/audit/plugin-usage");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var root = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

        var unknown = Assert.Single(Group(root, "byPlugin"), p => Name(p) == "unknown");
        Assert.Equal(1, Prop(unknown, "calls"));
        // A detail truncated mid-JSON is not valid JSON; the plugin written first still survives.
        var cli = Assert.Single(Group(root, "byPlugin"), p => Name(p) == "cli-agent");
        Assert.Equal(1, Prop(cli, "calls"));
    }

    [Fact]
    public async Task PluginUsage_OnlyCountsToolCallEntries()
    {
        var message = new AuditEntry
        {
            Id = Guid.NewGuid(),
            CreatedAt = DateTimeOffset.UtcNow,
            Action = "message.sent",
            BotName = "BotA",
            Target = "room",
            Outcome = "done",
            Detail = AuditLog.ToolCallDetail("writer", null)
        };
        await SeedAsync(ToolCall("writer", "BotA", "github_create_issue", "done", DateTimeOffset.UtcNow), message);

        using var client = _factory.CreateAuthenticatedClient();
        using var response = await client.GetAsync("/api/audit/plugin-usage");

        var root = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        var writer = Assert.Single(Group(root, "byPlugin"), p => Name(p) == "writer");
        Assert.Equal(1, Prop(writer, "calls"));
    }

    [Fact]
    public async Task PluginUsage_EmptyLog_ReturnsEmptyGroupsNotError()
    {
        await SeedAsync();

        using var client = _factory.CreateAuthenticatedClient();
        using var response = await client.GetAsync("/api/audit/plugin-usage");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var root = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Empty(Group(root, "byPlugin"));
        Assert.Empty(Group(root, "byBot"));
    }

    [Fact]
    public async Task PluginUsage_FiltersByRoomAndWindow()
    {
        var elsewhere = Guid.NewGuid();
        var t0 = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        await SeedAsync(
            ToolCall("writer", "BotA", "github_create_issue", "done", t0, roomId: elsewhere),
            ToolCall("search", "BotB", "jira_search", "done", t0.AddYears(-2), roomId: elsewhere));

        using var client = _factory.CreateAuthenticatedClient();

        using (var otherRoom = await client.GetAsync($"/api/audit/plugin-usage?roomId={Guid.NewGuid()}"))
        {
            Assert.Equal(HttpStatusCode.OK, otherRoom.StatusCode);
            var root = JsonDocument.Parse(await otherRoom.Content.ReadAsStringAsync()).RootElement;
            Assert.Empty(Group(root, "byPlugin"));
        }

        // The :O format puts a raw '+' in the query string, which decodes to a space and fails TryParseInstant;
        // the web client sends the same shape as the export tests (AuditExportTests.cs:81).
        using (var window = await client.GetAsync(
            $"/api/audit/plugin-usage?from={t0.AddDays(-1):yyyy-MM-ddTHH:mm:ssZ}&to={t0.AddDays(1):yyyy-MM-ddTHH:mm:ssZ}"))
        {
            Assert.Equal(HttpStatusCode.OK, window.StatusCode);
            var root = JsonDocument.Parse(await window.Content.ReadAsStringAsync()).RootElement;
            var writer = Assert.Single(Group(root, "byPlugin"), p => Name(p) == "writer");
            Assert.Equal(1, Prop(writer, "calls"));
            Assert.DoesNotContain(Group(root, "byPlugin"), p => Name(p) == "search");
        }
    }

    [Fact]
    public async Task PluginUsage_DoesNotLeakSecretsFromArguments()
    {
        const string secret = "sk-pluginusage-leak-1234567890";
        var entry = new AuditEntry
        {
            Id = Guid.NewGuid(),
            CreatedAt = DateTimeOffset.UtcNow,
            Action = "tool.call",
            BotName = "BotA",
            Target = "github_create_issue",
            Outcome = "done",
            Detail = AuditLog.ToolCallDetail("writer", new Dictionary<string, object?> { ["token"] = secret })
        };
        await SeedAsync(entry);

        using var client = _factory.CreateAuthenticatedClient();
        using var response = await client.GetAsync("/api/audit/plugin-usage");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain(secret, body);
        var root = JsonDocument.Parse(body).RootElement;
        Assert.Equal(1, Prop(Assert.Single(Group(root, "byPlugin"), p => Name(p) == "writer"), "calls"));
    }

    [Fact]
    public async Task PluginUsage_RejectsMalformedWindowLikeTheExportDoes()
    {
        await SeedAsync(ToolCall("writer", "BotA", "github_create_issue", "done", DateTimeOffset.UtcNow));

        using var client = _factory.CreateAuthenticatedClient();
        using var response = await client.GetAsync("/api/audit/plugin-usage?from=not-a-date");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public void ToolCallDetail_PlusArgs_PlaysThePluginFirstSoTruncationCannotDropIt()
    {
        var detail = AuditLog.ToolCallDetail("writer", new Dictionary<string, object?> { ["q"] = "hello" });

        Assert.StartsWith("""{"plugin":"writer",""", detail);
        Assert.Contains("\"q\":\"hello\"", detail);
    }

    [Fact]
    public void ToolCallDetail_WithoutPlugin_NamesItUnknown()
    {
        var detail = AuditLog.ToolCallDetail(null, new Dictionary<string, object?> { ["q"] = "hello" });

        Assert.StartsWith("""{"plugin":"unknown",""", detail);
    }

    [Fact]
    public void ToolCallDetail_WithNoArguments_StillNamesThePlugin()
    {
        var detail = AuditLog.ToolCallDetail("writer", arguments: null);

        Assert.Equal("""{"plugin":"writer"}""", detail);
    }

    [Fact]
    public void ToolCallDetail_RedactsArgumentsTheSameWayAsBefore()
    {
        const string secret = "sk-toolcaldetail-1234567890abcdef";
        var detail = AuditLog.ToolCallDetail("writer", new Dictionary<string, object?>
        {
            ["apiKey"] = secret,
            ["title"] = "Release notes"
        });

        Assert.DoesNotContain(secret, detail);
        Assert.Contains("\"title\":\"Release notes\"", detail);
        Assert.StartsWith("""{"plugin":"writer",""", detail);
    }

    [Fact]
    public void ToolCallDetail_WithAPluginArgument_KeepsTheRealPluginName()
    {
        // A tool argument literally named "plugin" must not be reported as the plugin that provided the tool.
        var detail = AuditLog.ToolCallDetail("writer", new Dictionary<string, object?> { ["plugin"] = "agy" });

        var root = JsonDocument.Parse(detail).RootElement;
        Assert.Equal("writer", root.GetProperty("plugin").GetString());
        Assert.Equal(["plugin"], root.EnumerateObject().Select(p => p.Name).ToArray());
    }

    [Fact]
    public async Task PluginUsage_IdKeyedRow_GroupsUnderThePluginsCurrentName()
    {
        // #808: usage is grouped by plugin id and labelled with the current registry name, so a plugin that was
        // recorded under an older name still reads as one series under the name the user sees today.
        var id = Guid.NewGuid();
        await SeedPluginAsync(id, "writer-v2");
        await SeedAsync(
            ToolCall("writer", "BotA", "github_create_issue", "done", DateTimeOffset.UtcNow.AddHours(-2), pluginId: id),
            ToolCall("writer-v2", "BotA", "github_create_issue", "done", DateTimeOffset.UtcNow, pluginId: id));

        using var client = _factory.CreateAuthenticatedClient();
        using var response = await client.GetAsync("/api/audit/plugin-usage");

        var root = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        var plugins = Group(root, "byPlugin");
        var writer = Assert.Single(plugins, p => Name(p) == "writer-v2");
        Assert.Equal(2, Prop(writer, "calls"));
    }

    [Fact]
    public async Task PluginUsage_LegacyNameOnlyRow_JoinsTheIdKeyedSeries()
    {
        // Rows written before #808 carry only the name. They must land in the same group as the id-keyed rows,
        // otherwise shipping the id split every existing plugin in two.
        var id = Guid.NewGuid();
        await SeedPluginAsync(id, "writer");
        var t0 = new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);
        await SeedAsync(
            ToolCall("writer", "BotA", "github_create_issue", "done", t0),                    // no id: pre-#808
            ToolCall("writer", "BotB", "github_create_issue", "done", t0.AddHours(1), pluginId: id));

        using var client = _factory.CreateAuthenticatedClient();
        using var response = await client.GetAsync("/api/audit/plugin-usage");

        var root = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        var writer = Assert.Single(Group(root, "byPlugin"), p => Name(p) == "writer");
        Assert.Equal(2, Prop(writer, "calls"));
    }

    [Fact]
    public async Task PluginUsage_UnregisteredId_FallsBackToTheRecordedName()
    {
        // A row whose plugin is gone from the registry (deleted, or the id written by a build that no longer
        // matches) cannot be resolved, so it keeps its own group under the name it recorded rather than being
        // folded into a live plugin's series.
        var live = Guid.NewGuid();
        await SeedPluginAsync(live, "writer");
        var t0 = new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);
        await SeedAsync(
            ToolCall("writer", "BotA", "github_create_issue", "done", t0, pluginId: live),
            ToolCall("archived", "BotA", "github_create_issue", "done", t0.AddHours(1), pluginId: Guid.NewGuid()));

        using var client = _factory.CreateAuthenticatedClient();
        using var response = await client.GetAsync("/api/audit/plugin-usage");

        var root = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        var plugins = Group(root, "byPlugin");
        var writer = Assert.Single(plugins, p => Name(p) == "writer");
        Assert.Equal(1, Prop(writer, "calls"));
        var archived = Assert.Single(plugins, p => Name(p) == "archived");
        Assert.Equal(1, Prop(archived, "calls"));
    }

    [Fact]
    public void ToolCallDetail_PlusId_WritesNameFirstThenIdAndIgnoresAnIdArgument()
    {
        var id = Guid.NewGuid();
        var detail = AuditLog.ToolCallDetail(
            "writer",
            new Dictionary<string, object?> { ["pluginId"] = id, ["q"] = "hello" },
            id);

        // Name first so truncation cannot drop it (#609 invariant), id second, and a tool argument literally
        // named "pluginId" must not forge the attribution.
        Assert.StartsWith($$"""{"plugin":"writer","pluginId":"{{id}}",""", detail);
        var root = JsonDocument.Parse(detail).RootElement;
        Assert.Equal([AuditLog.PluginDetailKey, AuditLog.PluginIdDetailKey, "q"],
            root.EnumerateObject().Select(p => p.Name).ToArray());
    }

    [Fact]
    public void ToolCallDetail_PlusEmptyId_OmitsTheKeyRatherThanWritingZeros()
    {
        var detail = AuditLog.ToolCallDetail("writer", null, Guid.Empty);

        Assert.Equal("""{"plugin":"writer"}""", detail);
    }

    [Fact]
    public void ToolCallDetail_PlusId_PlaysThePluginFirstSoTruncationKeepsTheName()
    {
        var detail = AuditLog.ToolCallDetail("writer", new Dictionary<string, object?> { ["q"] = "x" }, Guid.NewGuid());

        Assert.StartsWith("""{"plugin":"writer",""", detail);
    }

    private static IReadOnlyList<JsonElement> Group(JsonElement root, string property)
    {
        Assert.True(root.TryGetProperty(property, out var group), $"{property} missing from the response");
        Assert.Equal(JsonValueKind.Array, group.ValueKind);
        return group.EnumerateArray().ToList();
    }

    private static string Name(JsonElement entry) => entry.GetProperty("name").GetString()!;

    private static int Prop(JsonElement entry, string property) => entry.GetProperty(property).GetInt32();

    private static DateTimeOffset PropAt(JsonElement entry, string property) =>
        DateTimeOffset.Parse(entry.GetProperty(property).GetString()!, default, System.Globalization.DateTimeStyles.AdjustToUniversal);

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
