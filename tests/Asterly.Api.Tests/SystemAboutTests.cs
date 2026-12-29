using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Asterly.Api.Endpoints;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Asterly.Api.Tests;

public class SystemAboutTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _factory;

    // Own database: classes run in parallel, and two hosts creating the default one at the same time collide.
    public SystemAboutTests(WebApplicationFactory<Program> factory) => _factory = factory.WithWebHostBuilder(builder =>
        builder.UseSetting("ConnectionStrings:DefaultConnection", $"Data Source={Path.Combine(Path.GetTempPath(), $"asterly-about-{Guid.NewGuid():N}.db")}"));

    [Theory]
    [InlineData("1.17.54+abcdef1234567890", "1.17.54", "abcdef1234567890")]
    [InlineData("1.17.54", "1.17.54", null)]
    [InlineData("1.17.54+", "1.17.54", null)]
    [InlineData(null, "unknown", null)]
    [InlineData("", "unknown", null)]
    public void Parse_SplitsVersionAndCommit(string? raw, string version, string? commit)
    {
        var about = SystemAbout.Parse(raw);
        Assert.Equal(version, about.Version);
        Assert.Equal(commit, about.Commit);
        Assert.Equal("Asterly", about.Name);
        Assert.Equal("MIT", about.License);
    }

    [Fact]
    public async Task GetAbout_RequiresAuthentication()
    {
        using var client = _factory.CreateClient();
        var response = await client.GetAsync("/api/system/about");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task GetAbout_ReturnsOnlyProductFacts()
    {
        using var client = _factory.CreateAuthenticatedClient();
        var response = await client.GetAsync("/api/system/about");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var names = doc.RootElement.EnumerateObject().Select(p => p.Name).Order().ToArray();
        Assert.Equal(["commit", "license", "name", "version"], names);
        Assert.Equal("Asterly", doc.RootElement.GetProperty("name").GetString());
        Assert.Equal("MIT", doc.RootElement.GetProperty("license").GetString());
        Assert.False(string.IsNullOrWhiteSpace(doc.RootElement.GetProperty("version").GetString()));
    }
}
