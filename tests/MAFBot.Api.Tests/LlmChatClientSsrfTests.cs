using System.Collections.Concurrent;
using System.Net;
using System.Text;
using MAFBot.Api.Agents;
using MAFBot.Api.Data;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using AiChatMessage = Microsoft.Extensions.AI.ChatMessage;

namespace MAFBot.Api.Tests;

/// <summary>
/// #261: the inference path is the last outbound HTTP client built on an operator-configured URL whose
/// handler still chases redirects. MafBotHost.cs:83-88 registers the client named for
/// MultiProviderLlmClientFactory with ConnectTimeout only (AllowAutoRedirect keeps its default of true),
/// while :68-69 (discovery, #248), :70-79 (health probe) and the plugin clients (#256) turn it off;
/// MultiProviderLlmClientFactory.cs:16-19 is a static fallback HttpClient with the same exposure when no
/// factory is injected. Because the endpoint API key travels in the request headers, a redirecting or
/// compromised endpoint can aim the API process at an internal address and move the key with the hop.
///
/// These tests drive real loopback servers instead of a stub handler on purpose: with a stub, the stub
/// itself decides whether redirects are followed, so it would stay green before and after the fix.
/// </summary>
public sealed class LlmChatClientSsrfTests
{
    private const string ApiKey = "top-secret-endpoint-key";

    /// <summary>Minimal OpenAI-compatible completion, used as the "served normally" answer.</summary>
    private const string CompletionJson = """
        {"id":"cmpl-1","object":"chat.completion","created":1700000000,"model":"m",
         "choices":[{"index":0,"message":{"role":"assistant","content":"pong"},"finish_reason":"stop"}],
         "usage":{"prompt_tokens":1,"completion_tokens":1,"total_tokens":2}}
        """;

    private const string InternalJson = """{"service":"internal-metadata","iamRole":"super-admin"}""";

    /// <summary>
    /// A fake LLM provider. <paramref name="redirectFor"/> maps a request path to a Location, or null to
    /// serve the completion directly.
    /// </summary>
    private static async Task<StubLlmProvider> StartProviderAsync(Func<string, string?> redirectFor)
    {
        var app = BuildApp();
        var seen = new ConcurrentQueue<(string Path, string? Authorization)>();
        app.MapMethods("/{**path}", ["GET", "POST"], async (HttpContext context) =>
        {
            var path = context.Request.Path.Value ?? string.Empty;
            seen.Enqueue((path, AuthorizationOf(context)));
            var location = redirectFor(path);
            if (location is not null)
            {
                context.Response.StatusCode = (int)HttpStatusCode.Found;
                context.Response.Headers.Location = location;
                return;
            }
            await WriteJson(context, CompletionJson);
        });
        await app.StartAsync();
        return new StubLlmProvider(app, Address(app), seen);
    }

    private static async Task<StubLlmProvider> StartInternalEndpointAsync()
    {
        var app = BuildApp();
        var seen = new ConcurrentQueue<(string Path, string? Authorization)>();
        app.MapMethods("/{**path}", ["GET", "POST"], async (HttpContext context) =>
        {
            seen.Enqueue((context.Request.Path.Value ?? string.Empty, AuthorizationOf(context)));
            await WriteJson(context, InternalJson);
        });
        await app.StartAsync();
        return new StubLlmProvider(app, Address(app), seen);
    }

    private static WebApplication BuildApp()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
        return builder.Build();
    }

    private static string Address(WebApplication app) =>
        app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();

    private static string? AuthorizationOf(HttpContext context) =>
        context.Request.Headers.Authorization.ToString() is { Length: > 0 } auth ? auth : null;

    private static Task WriteJson(HttpContext context, string json)
    {
        context.Response.ContentType = "application/json";
        return context.Response.WriteAsync(json, Encoding.UTF8);
    }

    private static IChatClient ChatClientFor(string baseUrl) =>
        // No factory injected => MultiProviderLlmClientFactory falls back to SharedFallbackHttpClient
        // (MultiProviderLlmClientFactory.cs:16-19), the second exposure named in the issue.
        new MultiProviderLlmClientFactory(httpClientFactory: null).CreateClient(new LlmEndpoint
        {
            Id = Guid.NewGuid(),
            Name = "redirecting-endpoint",
            Provider = LlmProviderKind.OpenAiCompatible,
            BaseUrl = baseUrl,
            ApiKey = ApiKey,
            ModelId = "m"
        });

    /// <summary>
    /// Runs one chat turn and reports the outcome loosely: what matters is what the *other* server saw on
    /// the wire, so the test must not be sensitive to which exception the refused response produces.
    /// </summary>
    private static async Task<string> DriveOneChatTurnAsync(IChatClient client)
    {
        try
        {
            var response = await client.GetResponseAsync([new AiChatMessage(ChatRole.User, "Hi")]);
            return response.Text;
        }
        catch (Exception ex)
        {
            return $"threw {ex.GetType().Name}";
        }
    }

    // ---- Acceptance 1: the internal address must never be contacted -------------------------------

    // Loopback literals, so no assertion depends on a DNS answer of the test box.
    [Theory]
    [InlineData("/latest/meta-data/iam/security-credentials/")]
    [InlineData("/admin")]
    public async Task ConfiguredBaseUrlRedirectingToLoopback_InternalEndpointIsNeverContacted(string internalPath)
    {
        await using var internalEndpoint = await StartInternalEndpointAsync();
        var internalPort = new Uri(Address(internalEndpoint.App)).Port;
        await using var provider = await StartProviderAsync(_ => $"http://127.0.0.1:{internalPort}{internalPath}");

        var outcome = await DriveOneChatTurnAsync(ChatClientFor(provider.BaseUrl + "/v1"));

        Assert.True(internalEndpoint.Seen.IsEmpty,
            $"internal endpoint was contacted: {string.Join(", ", internalEndpoint.Seen.Select(h => $"{h.Path} auth={h.Authorization}"))}");
        Assert.DoesNotContain("super-admin", outcome);
    }

    [Theory]
    [InlineData("/latest/meta-data/iam/security-credentials/")]
    [InlineData("/admin")]
    public async Task ConfiguredBaseUrlRedirectingToLoopback_ApiKeyDoesNotReachTheInternalEndpoint(string internalPath)
    {
        await using var internalEndpoint = await StartInternalEndpointAsync();
        var internalPort = new Uri(Address(internalEndpoint.App)).Port;
        await using var provider = await StartProviderAsync(_ => $"http://127.0.0.1:{internalPort}{internalPath}");

        await DriveOneChatTurnAsync(ChatClientFor(provider.BaseUrl + "/v1"));

        // Whichever hop reached the internal address must not have carried the endpoint credential.
        Assert.DoesNotContain(internalEndpoint.Seen, hop => hop.Authorization?.Contains(ApiKey, StringComparison.Ordinal) == true);
    }

    // ---- Acceptance 3 + harness control -----------------------------------------------------------

    /// <summary>
    /// A redirect must not silently drop the request body or the credential on the same origin. Recorded
    /// on main @ 963307d: hop 1 carries the Bearer key, hop 2 (same host+port) arrives with NO Authorization
    /// header at all, yet still serves "pong" - so the strict "key on every hop" version of this assertion
    /// is wrong for HttpClient and the real requirement is acceptance 3: the key must never move to a
    /// *different* host, which the cross-host tests above cover.
    /// </summary>
    [Fact]
    public async Task SameHostRedirect_StillServesTheCompletion()
    {
        await using var provider = await StartProviderAsync(path =>
            path.Contains("/v1/", StringComparison.Ordinal) ? path.Replace("/v1/", "/mirror/", StringComparison.Ordinal) : null);

        var text = await DriveOneChatTurnAsync(ChatClientFor(provider.BaseUrl + "/v1"));

        Assert.Equal("pong", text);
        Assert.Equal(2, provider.Seen.Count);
        Assert.Contains(provider.Seen, hop => hop.Authorization?.Contains(ApiKey, StringComparison.Ordinal) == true);
    }

    /// <summary>
    /// Control for the recorder: a direct request (no redirect) must show the key on the wire.
    /// </summary>
    [Fact]
    public async Task DirectEndpointRequest_IsRecordedWithTheKey()
    {
        await using var provider = await StartProviderAsync(_ => null);

        var text = await DriveOneChatTurnAsync(ChatClientFor(provider.BaseUrl + "/v1"));

        Assert.Equal("pong", text);
        Assert.Contains(provider.Seen, hop => hop.Authorization?.Contains(ApiKey, StringComparison.Ordinal) == true);
    }

    // ---- Acceptance 2: the property lives in the registrations a stub cannot observe --------------

    [Fact]
    public void LlmChatClientsAreRegisteredWithoutHandlerLevelRedirects()
    {
        string ReadRepoFile(params string[] parts) => File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "..", Path.Combine(parts)));

        var host = ReadRepoFile("src", "MAFBot.Api", "MafBotHost.cs");
        var factory = ReadRepoFile("src", "MAFBot.Api", "Agents", "MultiProviderLlmClientFactory.cs");

        // Scoped to the inference-client registration block: every other AddHttpClient in that file already
        // sets AllowAutoRedirect = false, so an unscoped Contains() would stay green when this one regresses.
        var start = host.IndexOf("AddHttpClient(nameof(MultiProviderLlmClientFactory)", StringComparison.Ordinal);
        Assert.True(start >= 0, "MafBotHost.cs must register a named client for MultiProviderLlmClientFactory.");
        var rest = host[(start + "AddHttpClient(".Length)..];
        var nextRegistration = rest.IndexOf("AddHttpClient(", StringComparison.Ordinal);
        var block = nextRegistration < 0 ? rest : rest[..nextRegistration];

        Assert.Contains("AllowAutoRedirect = false", block);

        var fallbackStart = factory.IndexOf("SharedFallbackHttpClient", StringComparison.Ordinal);
        Assert.True(fallbackStart >= 0, "MultiProviderLlmClientFactory.cs must keep its fallback HttpClient field.");
        Assert.Contains("AllowAutoRedirect = false", factory[fallbackStart..(fallbackStart + 400)]);
    }

    // ---- Non-regression: hardening must not break ordinary inference ------------------------------

    [Fact]
    public async Task EndpointWithoutRedirect_ServesTheCompletionNormally()
    {
        await using var provider = await StartProviderAsync(_ => null);

        var text = await DriveOneChatTurnAsync(ChatClientFor(provider.BaseUrl + "/v1"));

        Assert.Equal("pong", text);
    }

    private sealed record StubLlmProvider(
        WebApplication App,
        string BaseUrl,
        ConcurrentQueue<(string Path, string? Authorization)> Seen) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() => await App.DisposeAsync();
    }
}
