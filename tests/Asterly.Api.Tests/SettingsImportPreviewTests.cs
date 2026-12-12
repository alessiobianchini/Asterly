using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Asterly.Api.Tests;

public class SettingsImportPreviewTests : IAsyncDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"mafbot-import-preview-{Guid.NewGuid():N}.db");
    private readonly WebApplicationFactory<Program> _factory;

    public SettingsImportPreviewTests()
    {
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.UseSetting("ConnectionStrings:DefaultConnection", $"Data Source={_dbPath}"));
    }

    private static JsonObject Bundle(JsonObject? extra = null, int version = 1) => new()
    {
        ["schemaVersion"] = version,
        ["exportedAt"] = "2026-12-05T10:00:00Z",
        ["includesSecrets"] = false,
        ["endpoints"] = new JsonArray(),
        ["plugins"] = new JsonArray(),
        ["bots"] = new JsonArray(),
        ["rooms"] = extra?["rooms"]?.DeepClone() ?? new JsonArray(),
    };

    [Fact]
    public async Task Preview_CountsCreatesAndUpdatesWithoutChangingAnything()
    {
        using var client = _factory.CreateAuthenticatedClient();
        var export = await client.GetFromJsonAsync<JsonObject>("/api/settings/export");
        var existingRoom = export!["rooms"]!.AsArray()[0]!["name"]!.GetValue<string>();
        var bundle = Bundle(new JsonObject
        {
            ["rooms"] = new JsonArray(
                new JsonObject { ["name"] = existingRoom, ["maxConsecutiveTurns"] = 4, ["botNames"] = new JsonArray(), ["pluginBindings"] = new JsonArray() },
                new JsonObject { ["name"] = "brand-new-room", ["maxConsecutiveTurns"] = 4, ["botNames"] = new JsonArray(), ["pluginBindings"] = new JsonArray() }),
        });

        using var response = await client.PostAsJsonAsync("/api/settings/import/preview", new { bundle, mode = "merge" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var preview = (await response.Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.Equal("merge", preview["mode"]!.GetValue<string>());
        var rooms = preview["rooms"]!;
        Assert.Equal(1, rooms["create"]!.GetValue<int>());
        Assert.Equal(1, rooms["update"]!.GetValue<int>());
        Assert.Equal(0, rooms["remove"]!.GetValue<int>());
        var after = await client.GetFromJsonAsync<JsonObject>("/api/settings/export");
        Assert.DoesNotContain(after!["rooms"]!.AsArray(), r => r!["name"]!.GetValue<string>() == "brand-new-room");
    }

    [Fact]
    public async Task Preview_InReplaceModeReportsWhatWillBeRemoved()
    {
        using var client = _factory.CreateAuthenticatedClient();
        var export = await client.GetFromJsonAsync<JsonObject>("/api/settings/export");
        var existingBots = export!["bots"]!.AsArray().Count;
        var existingRooms = export["rooms"]!.AsArray().Count;

        using var response = await client.PostAsJsonAsync("/api/settings/import/preview", new { bundle = Bundle(), mode = "replace" });

        var preview = (await response.Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.Equal("replace", preview["mode"]!.GetValue<string>());
        Assert.Equal(existingBots, preview["bots"]!["remove"]!.GetValue<int>());
        Assert.Equal(existingRooms, preview["rooms"]!["remove"]!.GetValue<int>());
        Assert.Equal(0, preview["rooms"]!["create"]!.GetValue<int>());
    }

    private static JsonObject BundleWithCredentialItems(bool includesSecrets)
    {
        var bundle = Bundle();
        bundle["includesSecrets"] = includesSecrets;
        bundle["endpoints"] = new JsonArray(new JsonObject
        {
            ["name"] = "remote-llm", ["provider"] = "OpenAiCompatible", ["baseUrl"] = "https://llm.example.test/v1",
            ["apiKey"] = null, ["modelId"] = "m", ["apiVersion"] = null, ["isDefault"] = false,
        });
        bundle["plugins"] = new JsonArray(
            new JsonObject { ["name"] = "team-notifier", ["kind"] = "builtin:notifier", ["endpointOrCommand"] = "https://hooks.example.test/***", ["isEnabled"] = true, ["configJson"] = "{}" },
            new JsonObject { ["name"] = "orders-db", ["kind"] = "builtin:sql-readonly", ["endpointOrCommand"] = "Data Source=db;Password=***", ["isEnabled"] = true, ["configJson"] = "{}" });
        return bundle;
    }

    [Fact]
    public async Task Preview_OfABundleWithoutSecrets_ListsTheCredentialsThatWillBeMissing()
    {
        using var client = _factory.CreateAuthenticatedClient();

        using var response = await client.PostAsJsonAsync("/api/settings/import/preview", new { bundle = BundleWithCredentialItems(false), mode = "replace" });

        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        var preview = (await response.Content.ReadFromJsonAsync<JsonObject>())!;
        var missing = preview["credentialsMissing"]!.AsArray().Select(n => n!.GetValue<string>()).ToList();
        Assert.Contains("endpoint: remote-llm", missing);
        Assert.Contains("plugin: team-notifier", missing);
        Assert.Contains("plugin: orders-db", missing);
    }

    [Fact]
    public async Task Preview_OfABundleWithSecrets_ListsNoMissingCredentials()
    {
        using var client = _factory.CreateAuthenticatedClient();
        var bundle = BundleWithCredentialItems(true);
        bundle["endpoints"]![0]!["apiKey"] = "real-key";
        bundle["plugins"]![0]!["endpointOrCommand"] = "https://hooks.example.test/real";
        bundle["plugins"]![1]!["endpointOrCommand"] = "Data Source=db;Password=real";

        using var response = await client.PostAsJsonAsync("/api/settings/import/preview", new { bundle, mode = "replace" });

        var preview = (await response.Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.Empty(preview["credentialsMissing"]!.AsArray());
    }

    [Theory]
    [InlineData(2)]
    [InlineData(0)]
    public async Task Preview_RejectsOtherSchemaVersions(int version)
    {
        using var client = _factory.CreateAuthenticatedClient();

        using var response = await client.PostAsJsonAsync("/api/settings/import/preview", new { bundle = Bundle(version: version), mode = "merge" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("schemaVersion", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Preview_RejectsMissingBundle()
    {
        using var client = _factory.CreateAuthenticatedClient();

        using var response = await client.PostAsJsonAsync("/api/settings/import/preview", new { mode = "merge" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    public async ValueTask DisposeAsync()
    {
        await _factory.DisposeAsync();
        foreach (var path in new[] { _dbPath, _dbPath + "-wal", _dbPath + "-shm" })
        {
            try { File.Delete(path); } catch (IOException) { }
        }
    }
}
