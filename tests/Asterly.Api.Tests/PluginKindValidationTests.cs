using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace Asterly.Api.Tests;

/// <summary>
/// #287: the "http(s) URL" rule for plugin endpoints compared the kind case-sensitively, so "Builtin:GitHub" skipped
/// it while provider dispatch still served the plugin, and the settings import copied kind and endpoint unchecked.
/// </summary>
public partial class SettingsApiTests
{
    private static object ImportBundleWithPlugin(string kind, string endpoint) => new
    {
        mode = "merge",
        bundle = new
        {
            schemaVersion = 1,
            exportedAt = DateTimeOffset.UtcNow,
            includesSecrets = false,
            endpoints = Array.Empty<object>(),
            plugins = new[] { new { name = "imported-http", kind, endpointOrCommand = endpoint, isEnabled = true, configJson = "{}" } },
            bots = Array.Empty<object>(),
            rooms = Array.Empty<object>()
        }
    };

    [Theory]
    [InlineData("Builtin:GitHub")]
    [InlineData("BUILTIN:JIRA")]
    [InlineData("builtin:github")]
    public async Task CreatePlugin_HttpKindInAnyCase_RejectsANonHttpEndpoint(string kind)
    {
        await using var fixture = CreateFixture();
        using var client = fixture.CreateClient();

        var response = await client.PostAsJsonAsync("/api/plugins", new
        {
            name = "casegh",
            kind,
            endpointOrCommand = "file:///C:/Windows/win.ini",
            isEnabled = true,
            configJson = "{}"
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task CreatePlugin_MixedCaseBuiltinKind_IsStoredNormalised()
    {
        await using var fixture = CreateFixture();
        using var client = fixture.CreateClient();

        var response = await client.PostAsJsonAsync("/api/plugins", new
        {
            name = "casegh",
            kind = "Builtin:GitHub",
            endpointOrCommand = "https://api.github.com",
            isEnabled = true,
            configJson = "{}"
        });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var created = await response.Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
        Assert.Equal("builtin:github", created.GetProperty("kind").GetString());
    }

    [Theory]
    [InlineData("/api/settings/import/preview")]
    [InlineData("/api/settings/import")]
    public async Task Import_HttpPluginKindWithNonHttpEndpoint_IsRejectedInPreviewAndApply(string path)
    {
        await using var fixture = CreateFixture();
        using var client = fixture.CreateClient();

        var response = await client.PostAsJsonAsync(path, ImportBundleWithPlugin("Builtin:Jira", "file:///C:/Windows/win.ini"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Import_HttpPluginKindWithHttpsEndpoint_StillImportsAndNormalisesTheKind()
    {
        await using var fixture = CreateFixture();
        using var client = fixture.CreateClient();

        var response = await client.PostAsJsonAsync("/api/settings/import", ImportBundleWithPlugin("Builtin:Jira", "https://acme.atlassian.net"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var plugins = await client.GetFromJsonAsync<List<JsonElement>>("/api/plugins", JsonOptions);
        Assert.Equal("builtin:jira", Assert.Single(plugins!, p => p.GetProperty("name").GetString() == "imported-http").GetProperty("kind").GetString());
    }
}
