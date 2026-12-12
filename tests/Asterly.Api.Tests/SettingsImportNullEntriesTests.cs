using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace Asterly.Api.Tests;

/// <summary>#292: null entries in an import bundle are a 400 that names the collection and index, not a 500.</summary>
public partial class SettingsApiTests
{
    [Theory]
    [InlineData("/api/settings/import/preview", """{"schemaVersion":1,"endpoints":[null]}""", "endpoints[0]")]
    [InlineData("/api/settings/import", """{"schemaVersion":1,"endpoints":[null]}""", "endpoints[0]")]
    [InlineData("/api/settings/import/preview", """{"schemaVersion":1,"plugins":[null]}""", "plugins[0]")]
    [InlineData("/api/settings/import", """{"schemaVersion":1,"bots":[null]}""", "bots[0]")]
    [InlineData("/api/settings/import", """{"schemaVersion":1,"rooms":[{"name":"ok"},null]}""", "rooms[1]")]
    [InlineData("/api/settings/import/preview", """{"schemaVersion":1,"rooms":[{"name":"x","botNames":[null]}]}""", "rooms[0].botNames[0]")]
    [InlineData("/api/settings/import", """{"schemaVersion":1,"rooms":[{"name":"x","botNames":[null]}]}""", "rooms[0].botNames[0]")]
    public async Task Import_NullEntries_Return400NamingTheEntry(string path, string bundleJson, string expectedPath)
    {
        await using var fixture = CreateFixture();
        using var client = fixture.CreateClient();
        using var content = new StringContent($$"""{"mode":"merge","bundle":{{bundleJson}}}""", System.Text.Encoding.UTF8, "application/json");

        using var response = await client.PostAsync(path, content);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = (await response.Content.ReadFromJsonAsync<JsonElement>(JsonOptions)).GetProperty("error").GetString();
        Assert.Contains(expectedPath, error);
    }
}
