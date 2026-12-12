using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace Asterly.Api.Tests;

public sealed class QaFindingsTests : IAsyncDisposable
{
    private const string SpaMarker = "<!doctype html><title>MAFBot SPA</title>";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"mafbot-qa-{Guid.NewGuid():N}");
    private readonly WebApplicationFactory<Program> _factory;

    public QaFindingsTests()
    {
        var webRoot = Path.Combine(_root, "wwwroot");
        Directory.CreateDirectory(webRoot);
        File.WriteAllText(Path.Combine(webRoot, "index.html"), SpaMarker);
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("ConnectionStrings:DefaultConnection", $"Data Source={Path.Combine(_root, "mafbot.db")}");
            builder.UseWebRoot(webRoot);
        });
    }

    public async ValueTask DisposeAsync()
    {
        await _factory.DisposeAsync();
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // Best effort: a locked temp folder must not fail the test.
        }
    }

    [Theory]
    [InlineData("GET", "/api/this-route-does-not-exist")]
    [InlineData("POST", "/api/rooms/not-a-guid/whatever")]
    [InlineData("GET", "/api/health/unknown")]
    public async Task UnknownApiRoute_Returns404Json_NotTheSpaIndex(string method, string path)
    {
        using var client = _factory.CreateAuthenticatedClient();

        var response = await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), path));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Not found.", body.GetProperty("error").GetString());
    }

    [Fact]
    public async Task UnknownApiRoute_WithoutToken_IsStill401()
    {
        using var client = _factory.CreateClient();

        var response = await client.GetAsync("/api/this-route-does-not-exist");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/rooms/some-client-route")]
    public async Task SpaRoutes_StillServeIndexHtml(string path)
    {
        using var client = _factory.CreateAuthenticatedClient();

        var response = await client.GetAsync(path);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(SpaMarker, await response.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("/api/health")]
    [InlineData("/api/health/ready")]
    public async Task HealthEndpoints_StillWork(string path)
    {
        using var factory = _factory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
                services.AddHttpClient(Observability.HealthProbeClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => new ReadyLlmProbeHandler())));
        using var client = factory.CreateClient();

        var response = await client.GetAsync(path);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task KnownApiRoute_StillAnswers()
    {
        using var client = _factory.CreateAuthenticatedClient();

        var response = await client.GetAsync("/api/rooms");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task CreateRoom_RejectsNamesLongerThan100Characters_AndAccepts100()
    {
        using var client = _factory.CreateAuthenticatedClient();

        var tooLong = await client.PostAsJsonAsync("/api/rooms", new { name = new string('n', 101) });
        Assert.Equal(HttpStatusCode.BadRequest, tooLong.StatusCode);
        var body = await tooLong.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains("100", body.GetProperty("error").GetString());

        var atLimit = await client.PostAsJsonAsync("/api/rooms", new { name = "  " + new string('m', 100) + "  " });
        Assert.Equal(HttpStatusCode.Created, atLimit.StatusCode);
    }

    [Fact]
    public async Task UpdateRoom_RejectsNamesLongerThan100Characters()
    {
        using var client = _factory.CreateAuthenticatedClient();
        var created = await client.PostAsJsonAsync("/api/rooms", new { name = "short" });
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        var response = await client.PutAsJsonAsync($"/api/rooms/{id}", new { name = new string('n', 101) });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    private sealed class ReadyLlmProbeHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
    }

    [Fact]
    public async Task SettingsImport_RejectsRoomNamesLongerThan100Characters()
    {
        using var client = _factory.CreateAuthenticatedClient();

        var response = await client.PostAsJsonAsync("/api/settings/import", new
        {
            mode = "merge",
            bundle = new
            {
                schemaVersion = 1,
                exportedAt = DateTimeOffset.UtcNow,
                includesSecrets = false,
                rooms = new object[]
                {
                    new { name = new string('n', 101), maxConsecutiveTurns = 4, botNames = Array.Empty<string>(), pluginBindings = Array.Empty<string>() }
                }
            }
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains("100", body.GetProperty("error").GetString());
    }
}
