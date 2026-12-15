using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Asterly.Api.Tests;

/// <summary>
/// #248: POST /api/endpoints/{id}/discover-models sends the provider request with the *default*
/// HttpClient (LlmEndpointsApi.cs:158), which follows redirects inside the handler and connects to
/// whatever DNS answers at that moment. A BaseUrl that answers 302 -> 127.0.0.1 / 169.254.169.254 is
/// therefore fetched from the API process. The hardening must vet every hop WITHOUT breaking the
/// supported case: an operator who configures a loopback BaseUrl directly (Ollama / LM Studio, see
/// SettingsApiTests.cs:644,662,707) still gets 200 OK.
/// </summary>
public class ModelDiscoverySsrfTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Records every URL the pipeline asked for. <paramref name="followRedirects"/> mirrors the handler
    /// configuration: the platform default (true) is what the discovery client used before #248, and the
    /// discovery client registered by the fix behaves like false, so the endpoint itself has to walk the hops.
    /// </summary>
    private sealed class StubHandler(Func<Uri, HttpResponseMessage> respond, bool followRedirects) : HttpMessageHandler
    {
        public List<Uri> Requested { get; } = [];

        public List<AuthenticationHeaderValue?> Authorization { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var current = request.RequestUri!;
            HttpResponseMessage? response = null;

            for (var hop = 0; hop <= 5; hop++)
            {
                Requested.Add(current);
                Authorization.Add(request.Headers.Authorization);
                response?.Dispose();
                response = respond(current);
                if (!followRedirects || !IsRedirect(response.StatusCode) || response.Headers.Location is not { } location)
                {
                    return response;
                }

                current = location.IsAbsoluteUri ? location : new Uri(current, location);
                await Task.Yield();
            }

            return new HttpResponseMessage(HttpStatusCode.GatewayTimeout);
        }

        private static bool IsRedirect(HttpStatusCode code) =>
            code is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther
                or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect;
    }

    [Theory]
    [InlineData("http://127.0.0.1:8080/latest/meta-data/")]
    [InlineData("http://169.254.169.254/latest/meta-data/iam/security-credentials/")]
    [InlineData("http://10.0.0.5/admin")]
    [InlineData("http://[::1]/")]
    public async Task DiscoverModels_BaseUrlRedirectingToPrivateAddress_IsRefusedAndNeverRequested(string redirectTarget)
    {
        var handler = new StubHandler(url => url.AbsoluteUri.EndsWith("/v1/models")
            ? new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new Uri(redirectTarget) } }
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"data":[{"id":"pwned"}]}""") },
            followRedirects: false);

        await using var fixture = new Fixture(handler);
        using var client = fixture.CreateClient();

        var created = await client.PostAsJsonAsync("/api/endpoints", new
        {
            name = "redirecting-public",
            baseUrl = "http://provider.example/v1",
            apiKey = "endpoint-secret-key",
            modelId = "gpt-test",
            isDefault = false
        });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var endpoint = await created.Content.ReadFromJsonAsync<EndpointDto>(JsonOptions);
        Assert.NotNull(endpoint);

        var response = await client.PostAsync($"/api/endpoints/{endpoint.Id}/discover-models", null);
        var body = await response.Content.ReadAsStringAsync();

        // (1) The vetted hop must be refused with a 4xx, not silently served or reported as a generic 502.
        Assert.True((int)response.StatusCode is >= 400 and < 500,
            $"expected a 4xx refusal for a redirect to a private address, got {(int)response.StatusCode}: {body}");

        // (2) The internal address must never have been contacted at all.
        Assert.DoesNotContain(handler.Requested, uri => !uri.Host.Equals("provider.example", StringComparison.OrdinalIgnoreCase));

        // (3) Neither the key nor the internal URL may be echoed back to the caller.
        Assert.DoesNotContain("endpoint-secret-key", body);
        Assert.DoesNotContain(new Uri(redirectTarget).ToString(), body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task DiscoverModels_LoopbackBaseUrlConfiguredDirectly_StillSucceeds()
    {
        // The supported local-provider case must survive the hardening: the vetting applies to hops the
        // operator did not configure, not to the BaseUrl they typed on purpose.
        var handler = new StubHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"data":[{"id":"llama-local"}]}""") },
            followRedirects: false);

        await using var fixture = new Fixture(handler);
        using var client = fixture.CreateClient();

        var created = await client.PostAsJsonAsync("/api/endpoints", new
        {
            name = "local-ollama",
            baseUrl = "http://127.0.0.1:11434/v1",
            apiKey = "",
            modelId = "llama3",
            isDefault = false
        });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var endpoint = await created.Content.ReadFromJsonAsync<EndpointDto>(JsonOptions);
        Assert.NotNull(endpoint);

        var response = await client.PostAsync($"/api/endpoints/{endpoint.Id}/discover-models", null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var discovered = await response.Content.ReadFromJsonAsync<DiscoverDto>(JsonOptions);
        Assert.NotNull(discovered);
        Assert.Equal(["llama-local"], discovered.Models);
        Assert.Single(handler.Requested);
    }

    [Fact]
    public async Task DiscoverModels_RedirectStaysOnPublicHost_IsFollowedAndDoesNotLeakKeyIntoResponse()
    {
        // A public literal address, so the vetting decision never depends on a DNS lookup the test machine
        // may or may not answer. #625 made the RFC 5737 documentation blocks refuse-worthy, so TEST-NET can no
        // longer stand in for "public" here.
        var handler = new StubHandler(url => url.Host.Equals("provider.example", StringComparison.OrdinalIgnoreCase)
            ? new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new Uri("http://93.184.216.34/v1/models") } }
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"data":[{"id":"served"}]}""") },
            followRedirects: false);

        await using var fixture = new Fixture(handler);
        using var client = fixture.CreateClient();

        var created = await client.PostAsJsonAsync("/api/endpoints", new
        {
            name = "public-redirect",
            baseUrl = "http://provider.example/v1",
            apiKey = "endpoint-secret-key",
            modelId = "gpt-test",
            isDefault = false
        });
        var endpoint = await created.Content.ReadFromJsonAsync<EndpointDto>(JsonOptions);
        Assert.NotNull(endpoint);

        var response = await client.PostAsync($"/api/endpoints/{endpoint.Id}/discover-models", null);
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.DoesNotContain("endpoint-secret-key", body);
        Assert.Equal(2, handler.Requested.Count);
        // A hop that leaves the configured host must not take the endpoint credential with it.
        Assert.NotNull(handler.Authorization[0]);
        Assert.Null(handler.Authorization[1]);
    }

    /// <summary>
    /// The stub factories in this suite hand back the same handler for every client name, so the tests above
    /// cannot see whether production actually turns off handler-level redirects. This does: if that
    /// registration is dropped, discovery silently follows redirects inside SocketsHttpHandler again.
    /// </summary>
    [Fact]
    public void DiscoveryUsesItsOwnClientWithoutHandlerLevelRedirects()
    {
        string ReadRepoFile(params string[] parts) => File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "..", Path.Combine(parts)));

        var host = ReadRepoFile("src", "Asterly.Api", "AsterlyHost.cs");
        var api = ReadRepoFile("src", "Asterly.Api", "Endpoints", "LlmEndpointsApi.cs");

        // Scoped to the discovery registration: every other client in that file already sets
        // AllowAutoRedirect = false, so an unscoped Contains() would stay green when the discovery line goes.
        var start = host.IndexOf("AddHttpClient(LlmEndpointsApi.DiscoveryHttpClientName)", StringComparison.Ordinal);
        Assert.True(start >= 0, "AsterlyHost.cs must register a dedicated client for model discovery.");
        var rest = host[(start + "AddHttpClient(".Length)..];
        var nextRegistration = rest.IndexOf("AddHttpClient(", StringComparison.Ordinal);
        var block = nextRegistration < 0 ? rest : rest[..nextRegistration];

        Assert.Contains("AllowAutoRedirect = false", block);
        Assert.Contains("CreateClient(DiscoveryHttpClientName)", api);
        Assert.DoesNotContain("CreateClient()", api);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"mafbot-248-{Guid.NewGuid():N}.db");
        private readonly WebApplicationFactory<Program> _factory;

        public Fixture(HttpMessageHandler handler)
        {
            _factory = new WebApplicationFactory<Program>()
                .WithWebHostBuilder(builder =>
                {
                    builder.UseSetting("ConnectionStrings:DefaultConnection", $"Data Source={_dbPath}");
                    builder.ConfigureServices(services =>
                    {
                        services.RemoveAll<IHttpClientFactory>();
                        services.AddSingleton<IHttpClientFactory>(new Factory(handler));
                    });
                });
        }

        public HttpClient CreateClient() => _factory.CreateAuthenticatedClient();

        public async ValueTask DisposeAsync()
        {
            await _factory.DisposeAsync();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (File.Exists(_dbPath))
            {
                File.Delete(_dbPath);
            }
        }

        private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
        {
            public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
        }
    }

    private sealed record EndpointDto(Guid Id, string Name, string BaseUrl, bool HasApiKey);

    private sealed record DiscoverDto(string[] Models);
}
