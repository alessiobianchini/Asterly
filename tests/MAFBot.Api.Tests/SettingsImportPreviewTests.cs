using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc.Testing;

namespace MAFBot.Api.Tests;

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
