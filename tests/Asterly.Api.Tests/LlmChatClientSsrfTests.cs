using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Asterly.Api.Agents;
using Asterly.Api.Data;
using Asterly.Api.Plugins;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using AiChatMessage = Microsoft.Extensions.AI.ChatMessage;

namespace Asterly.Api.Tests;

/// <summary>
/// #261: the inference path is the last outbound HTTP client built on an operator-configured URL whose
/// handler still chases redirects. AsterlyHost.cs:83-88 registers the client named for
/// MultiProviderLlmClientFactory with ConnectTimeout only (AllowAutoRedirect keeps its default of true),
/// while :68-69 (discovery, #248), :70-79 (health probe) and the plugin clients (#256) turn it off;
/// MultiProviderLlmClientFactory.cs:16-19 is a static fallback HttpClient with the same exposure when no
/// factory is injected. Because the endpoint API key travels in the request headers, a redirecting or
/// compromised endpoint can aim the API process at an internal address and move the key with the hop.
///
/// These tests drive real loopback servers instead of a stub handler on purpose: with a stub, the stub
/// itself decides whether redirects are followed, so it would stay green before and after the fix.
/// </summary>
public sealed class LlmChatClientSsrfTests : IDisposable
{
    private const string ApiKey = "top-secret-endpoint-key";

    // Only the DI test needs a host, and a host needs a database plus a Data Protection keyring (#261 review):
    // same layout as AccessControlTests.cs:23-40, removed when the class is done.
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"mafbot-261-{Guid.NewGuid():N}");

    public LlmChatClientSsrfTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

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

    private static LlmEndpoint Endpoint(string baseUrl) => new()
    {
        Id = Guid.NewGuid(),
        Name = "redirecting-endpoint",
        Provider = LlmProviderKind.OpenAiCompatible,
        BaseUrl = baseUrl,
        ApiKey = ApiKey,
        ModelId = "m"
    };

    private static IChatClient ChatClientFor(string baseUrl) =>
        // No factory injected => MultiProviderLlmClientFactory falls back to SharedFallbackHttpClient
        // (MultiProviderLlmClientFactory.cs:16-19), the second exposure named in the issue.
        new MultiProviderLlmClientFactory(httpClientFactory: null).CreateClient(Endpoint(baseUrl));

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

        var host = ReadRepoFile("src", "Asterly.Api", "AsterlyHost.cs");
        var factory = ReadRepoFile("src", "Asterly.Api", "Agents", "MultiProviderLlmClientFactory.cs");

        // Scoped to the inference-client registration block: every other AddHttpClient in that file already
        // sets AllowAutoRedirect = false, so an unscoped Contains() would stay green when this one regresses.
        var start = host.IndexOf("AddHttpClient(nameof(MultiProviderLlmClientFactory)", StringComparison.Ordinal);
        Assert.True(start >= 0, "AsterlyHost.cs must register a named client for MultiProviderLlmClientFactory.");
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

    // ---- Review findings on #263: the DI path and the hop cap, neither covered above --------------

    /// <summary>
    /// Finding 1: every test above resolves the factory with httpClientFactory: null, so they all exercise the
    /// static fallback. Production goes through the client named for MultiProviderLlmClientFactory, registered in
    /// AsterlyHost.cs:88-107 - and a source-level guard can only prove a string is in a file, not that the DI graph
    /// still hands out a vetting client. Two assertions pin that client down:
    /// </summary>
    [Fact]
    public async Task RegisteredFactoryClient_SameOriginRedirect_ServesTheCompletionFromTheSecondHop()
    {
        await using var provider = await StartProviderAsync(path =>
            path.Contains("/v1/", StringComparison.Ordinal) ? path.Replace("/v1/", "/mirror/", StringComparison.Ordinal) : null);

        await using var host = CreateHost();
        var outcome = await DriveOneChatTurnAsync(
            host.Services.GetRequiredService<ILlmClientFactory>().CreateClient(Endpoint(provider.BaseUrl + "/v1")));

        // Proof of wiring rather than of hardening: AllowAutoRedirect is off on the inner handler, so a second hop
        // can only happen if EndpointRedirectPolicy replayed it. Drop handlers.Add(...) at AsterlyHost.cs:106 and
        // this stops after one hop with no completion, instead of silently passing forever.
        Assert.Equal("pong", outcome);
        Assert.Equal(2, provider.Seen.Count);
    }

    /// <summary>Same registered client, the refusal side of #261: the hop into an internal address is never sent.</summary>
    [Fact]
    public async Task RegisteredFactoryClient_RedirectingToLoopback_InternalEndpointIsNeverContacted()
    {
        await using var internalEndpoint = await StartInternalEndpointAsync();
        var internalPort = new Uri(Address(internalEndpoint.App)).Port;
        await using var provider = await StartProviderAsync(_ => $"http://127.0.0.1:{internalPort}/admin");

        await using var host = CreateHost();
        var outcome = await DriveOneChatTurnAsync(
            host.Services.GetRequiredService<ILlmClientFactory>().CreateClient(Endpoint(provider.BaseUrl + "/v1")));

        Assert.True(internalEndpoint.Seen.IsEmpty,
            $"internal endpoint was contacted through the registered client: {string.Join(", ", internalEndpoint.Seen.Select(h => h.Path))}");
        Assert.DoesNotContain("super-admin", outcome);
    }

    private WebApplicationFactory<Program> CreateHost() => new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
    {
        builder.UseSetting("ConnectionStrings:DefaultConnection", $"Data Source={DbPath}");
        builder.UseSetting("DataProtection:KeysPath", Path.Combine(_root, "keys"));
    });

    private string DbPath => Path.Combine(_root, "mafbot.db");

    /// <summary>
    /// Finding 2: the cap in EndpointRedirectPolicy.cs:42 is the only thing preventing an endless request loop
    /// when an endpoint redirects to itself on the same origin - the branch at :63-69 replays those hops without
    /// any vetting, so no other test reaches it. The loop must stop after SafeWebFetch.MaxRedirects + 1 requests
    /// (same budget web_fetch already asserts in WebFetchSsrfTests.cs:83) and must not answer with the body.
    /// </summary>
    [Fact]
    public async Task SameOriginRedirectLoop_StopsAfterMaxRedirectsAndNeverServesTheBody()
    {
        var hopCount = 0;
        await using var provider = await StartProviderAsync(_ =>
        {
            hopCount++;
            return $"/loop/{hopCount}";
        });

        var outcome = await DriveOneChatTurnAsync(ChatClientFor(provider.BaseUrl + "/v1"));

        Assert.Equal(SafeWebFetch.MaxRedirects + 1, hopCount);
        Assert.DoesNotContain("pong", outcome);
    }

    // ---- #265: a refused hop must leave a server-side trace, without naming the target ------------

    /// <summary>
    /// A veto in EndpointRedirectPolicy reaches the user only as an opaque SDK error, so an operator cannot tell
    /// "the endpoint 302'd somewhere forbidden" from a network failure. Each refusal must therefore write one Warning
    /// line with the reason and the hop index - and never the target address, which is internal and must not land in
    /// the log file (#239 caps size, not sensitivity).
    /// </summary>
    [Fact]
    public async Task RedirectRefusal_LogsOneWarning_WithReasonAndHopIndex_AndWithoutTheTargetUrl()
    {
        var logs = new ScopeCapturingLoggerProvider();
        await using var internalEndpoint = await StartInternalEndpointAsync();
        var internalAddress = Address(internalEndpoint.App);
        var internalPort = new Uri(internalAddress).Port;
        await using var provider = await StartProviderAsync(_ => $"{internalAddress}/admin");

        await using var host = CreateHostWithLogs(logs);
        await DriveOneChatTurnAsync(
            host.Services.GetRequiredService<ILlmClientFactory>().CreateClient(Endpoint(provider.BaseUrl + "/v1")));

        var refusals = logs.Entries
            .Where(e => e.Category.Contains(nameof(EndpointRedirectPolicy), StringComparison.Ordinal))
            .ToList();

        var refusal = Assert.Single(refusals);
        Assert.Equal(LogLevel.Warning, refusal.Level);
        Assert.Contains("private or loopback", refusal.Message);
        Assert.Contains("hop 1", refusal.Message);
        // #267 amended this assertion: it used to demand the literal "127.0.0.1" stay out of the line, which became
        // unsatisfiable the moment #267 acceptance 4 requires the *configured* origin (also 127.0.0.1 here) to be
        // named. The invariant that actually matters is that the refused destination is not described: its own port
        // and address are absent. The configured origin being present is asserted in the test below.
        Assert.DoesNotContain($":{internalPort}", refusal.Message);
        Assert.DoesNotContain(internalAddress, refusal.Message);
        Assert.DoesNotContain(ApiKey, refusal.Message);
    }

    /// <summary>The hop cap must be traceable too: a self-redirecting endpoint otherwise looks like a timeout.</summary>
    [Fact]
    public async Task RedirectHopCap_LogsOneWarning_NamingTheLimit()
    {
        var logs = new ScopeCapturingLoggerProvider();
        var hopCount = 0;
        await using var provider = await StartProviderAsync(_ =>
        {
            hopCount++;
            return $"/loop/{hopCount}";
        });

        await using var host = CreateHostWithLogs(logs);
        await DriveOneChatTurnAsync(
            host.Services.GetRequiredService<ILlmClientFactory>().CreateClient(Endpoint(provider.BaseUrl + "/v1")));

        var refusal = Assert.Single(logs.Entries, e => e.Category.Contains(nameof(EndpointRedirectPolicy), StringComparison.Ordinal));
        Assert.Equal(LogLevel.Warning, refusal.Level);
        Assert.Contains("too many times", refusal.Message);
    }

    private WebApplicationFactory<Program> CreateHostWithLogs(ScopeCapturingLoggerProvider logs) =>
        CreateHost().WithWebHostBuilder(builder => builder.ConfigureTestServices(services => services.AddLogging(b => b.AddProvider(logs))));

    // ---- #267: the refusal branches #263/#266 shipped without any test reaching them ----------------

    /// <summary>
    /// Acceptance 1: the credential-protection refusal (EndpointRedirectPolicy.cs:85-86) is the reason #261 exists,
    /// and no test executed it - every redirect test so far aims at loopback, which is refused three lines earlier by
    /// the private-address check at :80. A TEST-NET address (RFC 5737, reserved and unroutable) is public for
    /// IsPrivateOrLoopbackHost (192.0.2.1 matches none of the private ranges), so the hop falls through to the
    /// different-origin branch. The veto happens before any connect, so the test needs no network and resolves nothing.
    /// </summary>
    [Fact]
    public async Task RedirectToPublicNonLoopbackHost_Refused_WithoutContactingTheTarget()
    {
        var logs = new ScopeCapturingLoggerProvider();
        await using var provider = await StartProviderAsync(_ => "http://192.0.2.1/admin");

        await using var host = CreateHostWithLogs(logs);
        var outcome = await DriveOneChatTurnAsync(
            host.Services.GetRequiredService<ILlmClientFactory>().CreateClient(Endpoint(provider.BaseUrl + "/v1")));

        // Exactly one request on the wire, the configured endpoint: the hop never left the vetting handler.
        Assert.Single(provider.Seen);
        Assert.DoesNotContain("pong", outcome);

        var refusal = Assert.Single(logs.Entries, e => e.Category.Contains(nameof(EndpointRedirectPolicy), StringComparison.Ordinal));
        Assert.Equal(LogLevel.Warning, refusal.Level);
        Assert.Contains("different origin", refusal.Message);
        Assert.DoesNotContain("192.0.2.1", refusal.Message);
        Assert.DoesNotContain(ApiKey, refusal.Message);
    }

    /// <summary>
    /// Acceptance 2: a 302 that points outside http/https (EndpointRedirectPolicy.cs:67-69) must be refused, and the
    /// path where it matters is a local file: an endpoint answering the completion POST with Location: file:///...
    /// must not be handed to whatever would read it. Again no hop is attempted.
    /// </summary>
    [Fact]
    public async Task RedirectToNonHttpScheme_Refused_WithoutContactingTheTarget()
    {
        var logs = new ScopeCapturingLoggerProvider();
        await using var provider = await StartProviderAsync(_ => "file:///C:/Windows/win.ini");

        await using var host = CreateHostWithLogs(logs);
        var outcome = await DriveOneChatTurnAsync(
            host.Services.GetRequiredService<ILlmClientFactory>().CreateClient(Endpoint(provider.BaseUrl + "/v1")));

        Assert.Single(provider.Seen);
        Assert.DoesNotContain("pong", outcome);

        var refusal = Assert.Single(logs.Entries, e => e.Category.Contains(nameof(EndpointRedirectPolicy), StringComparison.Ordinal));
        Assert.Equal(LogLevel.Warning, refusal.Level);
        Assert.Contains("non-HTTP", refusal.Message);
        Assert.DoesNotContain("win.ini", refusal.Message);
        Assert.DoesNotContain(ApiKey, refusal.Message);
    }

    /// <summary>
    /// Acceptance 4, and the acceptance criteria of #267 collide here: #265 asserts the destination address stays out
    /// of the log (LlmChatClientSsrfTests.cs:365), while #267 wants the *configured* origin in it, otherwise an
    /// operator with several endpoints cannot tell which one was refused. Both are 127.0.0.1 in the loopback scenario,
    /// so the discriminating fact is the port: this test pins "configured host:port present, destination port absent".
    /// </summary>
    [Fact]
    public async Task RedirectRefusal_LogsTheConfiguredEndpoint_AndStillNeverTheDestination()
    {
        var logs = new ScopeCapturingLoggerProvider();
        await using var internalEndpoint = await StartInternalEndpointAsync();
        var internalAddress = Address(internalEndpoint.App);
        var internalPort = new Uri(internalAddress).Port;
        await using var provider = await StartProviderAsync(_ => $"{internalAddress}/admin");
        var configuredPort = new Uri(provider.BaseUrl).Port;

        await using var host = CreateHostWithLogs(logs);
        await DriveOneChatTurnAsync(
            host.Services.GetRequiredService<ILlmClientFactory>().CreateClient(Endpoint(provider.BaseUrl + "/v1")));

        var refusal = Assert.Single(logs.Entries, e => e.Category.Contains(nameof(EndpointRedirectPolicy), StringComparison.Ordinal));
        Assert.Equal(LogLevel.Warning, refusal.Level);
        Assert.Contains($"127.0.0.1:{configuredPort}", refusal.Message);
        Assert.DoesNotContain($":{internalPort}", refusal.Message);
        Assert.DoesNotContain(internalAddress, refusal.Message);
        Assert.DoesNotContain(ApiKey, refusal.Message);
    }

    private sealed record StubLlmProvider(
        WebApplication App,
        string BaseUrl,
        ConcurrentQueue<(string Path, string? Authorization)> Seen) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() => await App.DisposeAsync();
    }
}
