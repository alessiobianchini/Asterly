using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Asterly.Api.Data;
using Asterly.Api.Orchestration;
using Asterly.Api.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Asterly.Api.Tests;

/// <summary>
/// Access control: local token + cookie, CSRF/Host/loopback checks, security headers, rate limiting, forwarded headers.
/// </summary>
public sealed class AccessControlTests : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"mafbot-access-{Guid.NewGuid():N}");

    public AccessControlTests() => Directory.CreateDirectory(_root);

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

    [Fact]
    public async Task Api_WithoutCredentials_Returns401_ButHealthStaysPublic()
    {
        await using var factory = CreateHost();
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/api/rooms");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Contains("sign in", await response.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/health")).StatusCode);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "not-the-token");
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/rooms")).StatusCode);
    }

    [Fact]
    public async Task Api_WithBearerToken_Succeeds_AndTokenIsStoredInTheRestrictedKeyFolder()
    {
        await using var factory = CreateHost();
        using var client = factory.CreateClient();
        var token = factory.Services.GetRequiredService<AccessGate>().Token;

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/rooms")).StatusCode);

        Assert.True(token.Length >= 32);
        Assert.Equal(token, (await File.ReadAllTextAsync(Path.Combine(KeysPath, "access-token"))).Trim());

        // The token survives restarts.
        await factory.DisposeAsync();
        await using var restarted = CreateHost();
        Assert.Equal(token, restarted.Services.GetRequiredService<AccessGate>().Token);
    }

    [Fact]
    public async Task LoginCode_SetsHttpOnlyStrictCookie_AndIsSingleUse()
    {
        await using var factory = CreateHost();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });
        var code = factory.Services.GetRequiredService<AccessGate>().IssueLoginCode();

        var login = await client.GetAsync($"/auth/login?code={code}");
        Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
        Assert.Equal("/", login.Headers.Location?.OriginalString);
        var setCookie = Assert.Single(login.Headers.GetValues("Set-Cookie"));
        Assert.Contains("httponly", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=strict", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("path=/", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(code, setCookie);

        var cookie = setCookie.Split(';')[0];
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/rooms");
        request.Headers.Add("Cookie", cookie);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(request)).StatusCode);

        // The code cannot be replayed.
        var replay = await client.GetAsync($"/auth/login?code={code}");
        Assert.NotEqual(HttpStatusCode.Redirect, replay.StatusCode);
        Assert.False(replay.Headers.Contains("Set-Cookie"));
    }

    [Theory]
    [InlineData("/?room=abc", "/?room=abc")]
    [InlineData("//evil.example", "/")]
    [InlineData("/\\evil.example", "/")]
    [InlineData("https://evil.example", "/")]
    public async Task LoginCode_RedirectsOnlyToLocalReturnUrl(string returnUrl, string expected)
    {
        await using var factory = CreateHost();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });
        var code = factory.Services.GetRequiredService<AccessGate>().IssueLoginCode();

        var login = await client.GetAsync($"/auth/login?code={code}&returnUrl={Uri.EscapeDataString(returnUrl)}");

        Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
        Assert.Equal(expected, login.Headers.Location?.OriginalString);
    }

    [Fact]
    public async Task LoginForm_AcceptsOnlyTheAccessToken()
    {
        await using var factory = CreateHost();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });
        var token = factory.Services.GetRequiredService<AccessGate>().Token;

        var page = await client.GetAsync("/auth/login");
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Contains("<form", await page.Content.ReadAsStringAsync());

        var wrong = await client.PostAsync("/auth/login", new FormUrlEncodedContent([new("token", "wrong")]));
        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        Assert.False(wrong.Headers.Contains("Set-Cookie"));

        var ok = await client.PostAsync("/auth/login", new FormUrlEncodedContent([new("token", token)]));
        Assert.Equal(HttpStatusCode.Redirect, ok.StatusCode);
        Assert.Contains(AccessGate.CookieName, Assert.Single(ok.Headers.GetValues("Set-Cookie")));
    }

    // Issue 715: the tray and notification links carry a returnUrl. When the login code has expired the user has to
    // paste the token, and that page used to drop the destination, so a deep link landed on / instead.
    [Fact]
    public async Task LoginForm_KeepsReturnUrlWhenTheLoginCodeExpired()
    {
        await using var factory = CreateHost();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });

        var page = await client.GetAsync($"/auth/login?code=expired&returnUrl={Uri.EscapeDataString("/rooms/42?tab=sources")}");

        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Contains("value=\"/rooms/42?tab=sources\"", await page.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("/rooms/42", "/rooms/42")]
    [InlineData("//evil.example", "/")]
    [InlineData("/\\evil.example", "/")]
    [InlineData("https://evil.example", "/")]
    [InlineData(null, "/")]
    public async Task LoginForm_PostsReturnUrlAndRedirectsOnlyToLocalPaths(string? returnUrl, string expected)
    {
        await using var factory = CreateHost();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });
        var token = factory.Services.GetRequiredService<AccessGate>().Token;

        var fields = new List<KeyValuePair<string, string>> { new("token", token) };
        if (returnUrl is not null)
        {
            fields.Add(new("returnUrl", returnUrl));
        }

        var post = await client.PostAsync("/auth/login", new FormUrlEncodedContent(fields));

        Assert.Equal(HttpStatusCode.Redirect, post.StatusCode);
        Assert.Equal(expected, post.Headers.Location?.OriginalString);
    }

    [Fact]
    public async Task LoginForm_KeepsReturnUrlAfterAnInvalidToken()
    {
        await using var factory = CreateHost();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });

        var wrong = await client.PostAsync("/auth/login", new FormUrlEncodedContent([new("token", "wrong"), new("returnUrl", "/rooms/42")]));

        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        Assert.Contains("value=\"/rooms/42\"", await wrong.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("https://evil.example", HttpStatusCode.Forbidden)]
    [InlineData("http://localhost", HttpStatusCode.Created)]
    [InlineData("http://localhost:5173", HttpStatusCode.Created)] // Cors:AllowedOrigins (Vite dev server)
    [InlineData(null, HttpStatusCode.Created)]
    public async Task CookieAuth_RejectsCrossOriginStateChanges(string? origin, HttpStatusCode expected)
    {
        await using var factory = CreateHost();
        using var client = factory.CreateClient();
        var session = factory.Services.GetRequiredService<AccessGate>().IssueSession();

        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/rooms") { Content = JsonContent.Create(new { name = $"room-{Guid.NewGuid():N}" }) };
        request.Headers.Add("Cookie", $"{AccessGate.CookieName}={session}");
        if (origin is not null)
        {
            request.Headers.Add("Origin", origin);
        }

        Assert.Equal(expected, (await client.SendAsync(request)).StatusCode);
    }

    [Fact]
    public async Task CookieAuth_RejectsCrossSiteFetchWithoutOrigin()
    {
        await using var factory = CreateHost();
        using var client = factory.CreateClient();
        var session = factory.Services.GetRequiredService<AccessGate>().IssueSession();

        using var request = new HttpRequestMessage(HttpMethod.Delete, $"/api/rooms/{Guid.NewGuid()}");
        request.Headers.Add("Cookie", $"{AccessGate.CookieName}={session}");
        request.Headers.Add("Sec-Fetch-Site", "cross-site");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(request)).StatusCode);
    }

    // Issue 892: the ViteDev policy used to trust any absolute loopback origin while in Development.
    // Combined with AllowCredentials() that let a page served by any other local process read the
    // unauthenticated endpoints, so the configured list is now the whole policy in every environment.
    [Theory]
    [InlineData("http://localhost:5173", true)]   // Cors:AllowedOrigins (appsettings.json:77)
    [InlineData("http://127.0.0.1:5173", false)]  // loopback, but not on the allowlist
    [InlineData("http://localhost:9999", false)]
    [InlineData("http://[::1]:5173", false)]
    public async Task Cors_AllowsOnlyConfiguredOrigins_EvenInDevelopment(string origin, bool allowed)
    {
        await using var factory = CreateHost(environment: "Development");
        using var client = factory.CreateClient();

        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/health");
        request.Headers.Add("Origin", origin);
        using var response = await client.SendAsync(request);

        var hasAllowOrigin = response.Headers.TryGetValues("Access-Control-Allow-Origin", out var allowedOrigins);
        Assert.Equal(allowed, hasAllowOrigin);
        if (allowed)
        {
            Assert.Contains(origin, allowedOrigins!);
            Assert.Contains("true", response.Headers.GetValues("Access-Control-Allow-Credentials"));
        }
    }

    [Fact]
    public async Task Cors_BlankAllowedOrigins_FallsBackToTheDocumentedDefaultInsteadOfCrashingStartup()
    {
        // Cors:AllowedOrigins set to an empty or blank array used to be able to throw from WithOrigins.
        await using var factory = CreateHost(
            new Dictionary<string, string?> { ["Cors:AllowedOrigins:0"] = "" },
            environment: "Development");
        using var client = factory.CreateClient();

        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/health");
        request.Headers.Add("Origin", "http://localhost:5173");
        using var response = await client.SendAsync(request);

        Assert.True(response.Headers.TryGetValues("Access-Control-Allow-Origin", out var allowedOrigins));
        Assert.Contains("http://localhost:5173", allowedOrigins);
    }

    [Fact]
    public async Task ForeignHostHeader_IsRejected_AgainstDnsRebinding()
    {
        await using var factory = CreateHost();
        using var client = factory.CreateClient();

        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/health");
        request.Headers.Host = "attacker.example";
        Assert.Equal(HttpStatusCode.BadRequest, (await client.SendAsync(request)).StatusCode);
    }

    [Theory]
    [InlineData(null, HttpStatusCode.Forbidden)]
    [InlineData("true", HttpStatusCode.OK)]
    public async Task NonLoopbackClient_IsRejected_UnlessRemoteAccessIsAllowed(string? allowRemote, HttpStatusCode expected)
    {
        await using var factory = CreateHost(
            new Dictionary<string, string?> { ["Access:AllowRemote"] = allowRemote },
            remoteIp: IPAddress.Parse("192.168.1.50"));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", factory.Services.GetRequiredService<AccessGate>().Token);

        Assert.Equal(expected, (await client.GetAsync("/api/rooms")).StatusCode);
    }

    [Theory]
    [InlineData("http://127.0.0.1:5288", false, true)]
    [InlineData("http://localhost:5288;https://[::1]:7000", false, true)]
    [InlineData("http://0.0.0.0:5288", false, false)]
    [InlineData("http://*:5288", false, false)]
    [InlineData("http://+:5288", false, false)]
    [InlineData("http://192.168.1.10:5288", false, false)]
    [InlineData("http://0.0.0.0:5288", true, false)]
    [InlineData("https://0.0.0.0:7000", true, true)]
    [InlineData("http://127.0.0.1:5288;https://0.0.0.0:7000", true, true)]
    [InlineData("http://127.0.0.1:5288", true, true)]
    [InlineData(null, false, true)]
    public void BindingValidation_AllowsOnlyLoopbackUnlessRemoteIsAllowed(string? urls, bool allowRemote, bool valid)
    {
        var error = AccessControl.ValidateBindings(urls, allowRemote);
        Assert.Equal(valid, error is null);
        if (!valid)
        {
            Assert.Contains("Access:AllowRemote", error);
        }
    }

    [Theory]
    [InlineData("http://0.0.0.0:5288", true)]
    [InlineData("http://192.168.1.10:5288;http://localhost:5288", true)]
    public void BindingValidation_RemoteOverPlainHttpIsAllowedBehindATrustedProxy(string urls, bool hasTrustedProxy)
    {
        Assert.Null(AccessControl.ValidateBindings(urls, allowRemote: true, hasTrustedProxy: hasTrustedProxy));
    }

    [Fact]
    public void BindingValidation_PlainHttpRemoteErrorPointsToTheDocs()
    {
        var error = AccessControl.ValidateBindings("http://0.0.0.0:5288", allowRemote: true);

        Assert.Contains("HTTPS", error);
        Assert.Contains("ForwardedHeaders", error);
        Assert.Contains("configuration.md", error);
    }

    [Fact]
    public async Task Login_PostOverPlainHttpFromANonLoopbackPeer_IsRejected()
    {
        await using var factory = CreateHost(
            new Dictionary<string, string?> { ["Access:AllowRemote"] = "true" },
            remoteIp: IPAddress.Parse("192.168.1.50"));
        using var client = factory.CreateClient();
        var token = factory.Services.GetRequiredService<AccessGate>().Token;

        var response = await client.PostAsync("/auth/login", new FormUrlEncodedContent([new("token", token)]));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("HTTPS", await response.Content.ReadAsStringAsync());
        Assert.False(response.Headers.Contains("Set-Cookie"));
    }

    [Fact]
    public async Task AuthInfo_NamesTheKeysFolderToALoopbackPeerOnly()
    {
        await using var local = CreateHost();
        using var localClient = local.CreateClient();
        var info = await localClient.GetFromJsonAsync<JsonElement>("/auth/info");
        Assert.Equal(Path.GetDirectoryName(local.Services.GetRequiredService<AccessGate>().TokenPath), info.GetProperty("keysFolder").GetString());

        await using var remote = CreateHost(
            new Dictionary<string, string?> { ["Access:AllowRemote"] = "true" },
            remoteIp: IPAddress.Parse("192.168.1.50"));
        using var remoteClient = remote.CreateClient();
        var remoteInfo = await remoteClient.GetFromJsonAsync<JsonElement>("/auth/info");
        Assert.Equal(JsonValueKind.Null, remoteInfo.GetProperty("keysFolder").ValueKind);
    }

    [Fact]
    public async Task Login_PostOverHttps_FromANonLoopbackPeer_SetsASecureCookieAndHsts()
    {
        await using var factory = CreateHost(
            new Dictionary<string, string?> { ["Access:AllowRemote"] = "true" },
            remoteIp: IPAddress.Parse("192.168.1.50"));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
        var token = factory.Services.GetRequiredService<AccessGate>().Token;

        var response = await client.PostAsync("/auth/login", new FormUrlEncodedContent([new("token", token)]));

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Contains("secure", string.Join(';', response.Headers.GetValues("Set-Cookie")), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("max-age", string.Join(';', response.Headers.GetValues("Strict-Transport-Security")), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Login_PostOverPlainHttpFromLoopback_StillWorksWithRemoteAllowed()
    {
        await using var factory = CreateHost(new Dictionary<string, string?> { ["Access:AllowRemote"] = "true" });
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var token = factory.Services.GetRequiredService<AccessGate>().Token;

        var response = await client.PostAsync("/auth/login", new FormUrlEncodedContent([new("token", token)]));

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
    }

    [Fact]
    public async Task Startup_RefusesNonLoopbackBindingWithoutAllowRemote()
    {
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => AsterlyHost.BuildWebApplicationAsync(
        [
            "--urls", "http://0.0.0.0:5999",
            "--ConnectionStrings:DefaultConnection", $"Data Source={DbPath}",
            "--DataProtection:KeysPath", KeysPath
        ], configureBuilder: null, cancellationToken: default, machinePolicyRegistryValues: TestMachinePolicy.Absent));
        Assert.Contains("Access:AllowRemote", ex.Message);
    }

    [Fact]
    public async Task Responses_CarrySecurityHeaders_AndApiResponsesAreNotCached()
    {
        await using var factory = CreateHost();
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/api/health");
        Assert.Equal("nosniff", Assert.Single(response.Headers.GetValues("X-Content-Type-Options")));
        Assert.Equal("DENY", Assert.Single(response.Headers.GetValues("X-Frame-Options")));
        Assert.Equal("no-referrer", Assert.Single(response.Headers.GetValues("Referrer-Policy")));
        var csp = Assert.Single(response.Headers.GetValues("Content-Security-Policy"));
        Assert.Contains("default-src 'self'", csp);
        Assert.Contains("frame-ancestors 'none'", csp);
        Assert.Contains("object-src 'none'", csp);
        Assert.True(response.Headers.CacheControl?.NoStore);
    }

    [Fact]
    public async Task RateLimiting_Chat_Returns429WithRetryAfterAndReadableMessage()
    {
        await using var factory = CreateHost(new Dictionary<string, string?> { ["RateLimiting:ChatPermitsPerMinute"] = "2" });
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", factory.Services.GetRequiredService<AccessGate>().Token);
        var roomId = Guid.NewGuid();

        // Empty messages are rejected by the endpoint, but still count against the chat limit.
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync($"/api/rooms/{roomId}/chat", new { message = "" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync($"/api/rooms/{roomId}/chat", new { message = "" })).StatusCode);
        var limited = await client.PostAsJsonAsync($"/api/rooms/{roomId}/chat", new { message = "" });
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.True(limited.Headers.RetryAfter?.Delta > TimeSpan.Zero);
        Assert.Matches(@"^Too many requests\. Retry in \d+ s\.$", (await limited.Content.ReadFromJsonAsync<JsonElement>(JsonOptions)).GetProperty("error").GetString());

        // Approval decisions share the chat budget; other API calls do not.
        Assert.Equal(HttpStatusCode.TooManyRequests, (await client.PostAsJsonAsync($"/api/approvals/{Guid.NewGuid()}/resolve", new { approved = true })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/rooms")).StatusCode);
    }

    [Fact]
    public async Task RateLimiting_Api_Returns429_ButNeverLimitsHealthChecks()
    {
        await using var factory = CreateHost(new Dictionary<string, string?> { ["RateLimiting:ApiPermitsPerMinute"] = "3" });
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", factory.Services.GetRequiredService<AccessGate>().Token);

        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/rooms")).StatusCode);
        }

        Assert.Equal(HttpStatusCode.TooManyRequests, (await client.GetAsync("/api/rooms")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/health")).StatusCode);
    }

    [Theory]
    [InlineData(null, "127.0.0.1")]          // default: X-Forwarded-For is ignored, the audit IP cannot be spoofed
    [InlineData("127.0.0.1", "203.0.113.9")] // opt-in: trusted proxy
    public async Task ForwardedHeaders_AreHonouredOnlyFromConfiguredProxies(string? knownProxy, string expectedClientIp)
    {
        var orchestrator = new RecordingOrchestrator();
        await using var factory = CreateHost(
            new Dictionary<string, string?> { ["ForwardedHeaders:KnownProxies:0"] = knownProxy },
            remoteIp: IPAddress.Loopback,
            configureServices: services =>
            {
                services.RemoveAll<IGroupChatOrchestrator>();
                services.AddSingleton<IGroupChatOrchestrator>(orchestrator);
            });
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", factory.Services.GetRequiredService<AccessGate>().Token);

        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/approvals/{Guid.NewGuid()}/resolve")
        {
            Content = JsonContent.Create(new { approved = true })
        };
        request.Headers.Add("X-Forwarded-For", "203.0.113.9");
        await client.SendAsync(request);

        Assert.Equal(expectedClientIp, orchestrator.LastClientIp);
    }

    [Fact]
    public async Task Logout_ClearsTheAccessCookie_SoTheSessionCannotBeReused()
    {
        await using var factory = CreateHost();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });
        var code = factory.Services.GetRequiredService<AccessGate>().IssueLoginCode();

        var login = await client.GetAsync($"/auth/login?code={code}");
        var cookie = Assert.Single(login.Headers.GetValues("Set-Cookie")).Split(';')[0];

        using var before = new HttpRequestMessage(HttpMethod.Get, "/api/rooms");
        before.Headers.Add("Cookie", cookie);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(before)).StatusCode);

        var logout = await client.PostAsync("/auth/logout", content: null);

        Assert.Equal(HttpStatusCode.NoContent, logout.StatusCode);
        var allCleared = logout.Headers.GetValues("Set-Cookie").ToList();
        // The old cookie name is cleared too, so a session from before the rename cannot outlive the logout.
        Assert.Contains(allCleared, c => c.StartsWith($"{AccessGate.LegacyCookieName}=", StringComparison.Ordinal));
        var cleared = Assert.Single(allCleared, c => c.StartsWith($"{AccessGate.CookieName}=", StringComparison.Ordinal));
        Assert.Equal(string.Empty, cleared.Split(';')[0].Split('=')[1]);
        Assert.Contains("expires=thu, 01 jan 1970", cleared, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("path=/", cleared, StringComparison.OrdinalIgnoreCase);

        // The cleared value is not a credential: the same cookie string is now rejected.
        using var after = new HttpRequestMessage(HttpMethod.Get, "/api/rooms");
        after.Headers.Add("Cookie", $"{AccessGate.CookieName}=");
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(after)).StatusCode);
    }

    [Fact]
    public async Task Login_SetsTheAsterlyCookie()
    {
        await using var factory = CreateHost();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });
        var code = factory.Services.GetRequiredService<AccessGate>().IssueLoginCode();

        var login = await client.GetAsync($"/auth/login?code={code}");

        Assert.StartsWith("asterly_access=", Assert.Single(login.Headers.GetValues("Set-Cookie")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ACookieIssuedBeforeTheRename_StillSignsIn()
    {
        await using var factory = CreateHost();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });
        var session = factory.Services.GetRequiredService<AccessGate>().IssueSession();

        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/rooms");
        request.Headers.Add("Cookie", $"{AccessGate.LegacyCookieName}={session}");
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(request)).StatusCode);

        using var wrong = new HttpRequestMessage(HttpMethod.Get, "/api/rooms");
        wrong.Headers.Add("Cookie", $"{AccessGate.LegacyCookieName}=not-a-session");
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(wrong)).StatusCode);
    }

    [Fact]
    public async Task ACookieFromBeforeTheSessionsChange_IsNoLongerACredential()
    {
        await using var factory = CreateHost();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });
        var token = factory.Services.GetRequiredService<AccessGate>().Token;

        // Upgrade note (issue 586): cookies that held the token stop working, and the tray signs the user in again.
        foreach (var name in new[] { AccessGate.CookieName, AccessGate.LegacyCookieName })
        {
            using var replay = new HttpRequestMessage(HttpMethod.Get, "/api/rooms");
            replay.Headers.Add("Cookie", $"{name}={token}");
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(replay)).StatusCode);
        }

        // The token itself still works as a bearer credential, so hosts and scripts are unaffected.
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/rooms")).StatusCode);
    }

    // ------------------------------------------------- session revocation (issue 586)

    [Fact]
    public async Task SignIn_CookieCarriesASessionId_InsteadOfTheAccessToken()
    {
        await using var factory = CreateHost();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });
        var token = factory.Services.GetRequiredService<AccessGate>().Token;

        var cookie = await SignInAsync(factory, client);

        var value = cookie.Split('=')[1];
        Assert.NotEqual(token, value);
        Assert.DoesNotContain(token, value);
        Assert.Equal(HttpStatusCode.OK, (await GetWithCookieAsync(client, cookie)).StatusCode);
    }

    [Fact]
    public async Task SignOut_RevokesTheSessionSoACopiedCookieStopsWorking()
    {
        await using var factory = CreateHost();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });

        var cookie = await SignInAsync(factory, client);
        Assert.Equal(HttpStatusCode.OK, (await GetWithCookieAsync(client, cookie)).StatusCode);

        // The attacker replays the value they copied; signing out must kill it server-side, not only in this browser.
        // The browser presents its cookie with logout, so the test does the same (it has HandleCookies disabled).
        using var logout = new HttpRequestMessage(HttpMethod.Post, "/auth/logout");
        logout.Headers.Add("Cookie", cookie);
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(logout)).StatusCode);

        using var replay = new HttpRequestMessage(HttpMethod.Get, "/api/rooms");
        replay.Headers.Add("Cookie", cookie);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(replay)).StatusCode);
    }

    [Fact]
    public async Task RotateToken_RefusesTheOldBearerAndEverySession_AndAcceptsTheNewToken()
    {
        await using var factory = CreateHost();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });
        var gate = factory.Services.GetRequiredService<AccessGate>();
        var oldToken = gate.Token;
        var cookie = await SignInAsync(factory, client);

        var rotated = await RotateTokenAsync(client, oldToken);
        Assert.Equal(HttpStatusCode.OK, rotated.StatusCode);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", oldToken);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/rooms")).StatusCode);

        using var replay = new HttpRequestMessage(HttpMethod.Get, "/api/rooms");
        replay.Headers.Add("Cookie", cookie);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(replay)).StatusCode);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", gate.Token);
        Assert.NotEqual(oldToken, gate.Token);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/rooms")).StatusCode);

        // The file the gate reads is the source of truth, so a restart keeps the new token.
        Assert.Equal(gate.Token, (await File.ReadAllTextAsync(Path.Combine(KeysPath, "access-token"))).Trim());
    }

    [Fact]
    public async Task RotateToken_KeepsSessionsIssuedAfterTheRotation()
    {
        await using var factory = CreateHost();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });
        var token = factory.Services.GetRequiredService<AccessGate>().Token;

        Assert.Equal(HttpStatusCode.OK, (await RotateTokenAsync(client, token)).StatusCode);

        var fresh = await SignInAsync(factory, client);
        Assert.Equal(HttpStatusCode.OK, (await GetWithCookieAsync(client, fresh)).StatusCode);
    }

    [Fact]
    public async Task RotateToken_RecordsAnAuditEntry_ThatNamesNoToken()
    {
        await using var factory = CreateHost();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });
        var gate = factory.Services.GetRequiredService<AccessGate>();
        var oldToken = gate.Token;

        Assert.Equal(HttpStatusCode.OK, (await RotateTokenAsync(client, oldToken)).StatusCode);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", gate.Token);
        var entries = (await client.GetFromJsonAsync<List<JsonElement>>("/api/audit?limit=50"))!;
        var rotation = Assert.Single(entries, e => e.GetProperty("action").GetString() == "auth.token_rotated");
        Assert.Equal("success", rotation.GetProperty("outcome").GetString());

        var dump = rotation.GetRawText() + (await File.ReadAllTextAsync(Path.Combine(KeysPath, "access-token")));
        Assert.DoesNotContain(oldToken, dump);
        Assert.DoesNotContain(gate.Token, rotation.GetRawText());
    }

    [Fact]
    public async Task RotateToken_WithoutCredentials_IsRefusedAndChangesNothing()
    {
        await using var factory = CreateHost();
        using var client = factory.CreateClient();
        var token = factory.Services.GetRequiredService<AccessGate>().Token;

        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsync("/api/system/rotate-token", content: null)).StatusCode);
        Assert.Equal(token, factory.Services.GetRequiredService<AccessGate>().Token);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/rooms")).StatusCode);
    }

    [Fact]
    public async Task AuthFailuresAndTheRotationResponse_NeverEchoTheTokenOrTheSessionId()
    {
        await using var factory = CreateHost();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });
        var gate = factory.Services.GetRequiredService<AccessGate>();
        var token = gate.Token;
        var cookie = await SignInAsync(factory, client);

        await RotateTokenAsync(client, token);
        var rotationBody = await (await RotateTokenAsync(client, gate.Token)).Content.ReadAsStringAsync();

        using var refused = new HttpRequestMessage(HttpMethod.Get, "/api/rooms");
        refused.Headers.Add("Cookie", cookie);
        var refusedBody = await (await client.SendAsync(refused)).Content.ReadAsStringAsync();

        foreach (var body in new[] { rotationBody, refusedBody })
        {
            Assert.DoesNotContain("access-token", body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(token, body);
            Assert.DoesNotContain(gate.Token, body);
            Assert.DoesNotContain(cookie.Split('=')[1], body);
        }
    }

    [Fact]
    public async Task RotateToken_WhenTheAuditWriteFails_ReportsTheRotationAndKeepsTheOldTokenRefused()
    {
        await using var factory = CreateHost(configureServices: services =>
        {
            services.RemoveAll<AsterlyDbContext>();
            services.AddScoped<AsterlyDbContext>(sp => new AuditFailingDbContext(
                sp.GetRequiredService<DbContextOptions<AsterlyDbContext>>()));
        });
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });
        var gate = factory.Services.GetRequiredService<AccessGate>();
        var oldToken = gate.Token;
        var cookie = await SignInAsync(factory, client);

        var rotated = await RotateTokenAsync(client, oldToken);

        // The rotation already took effect, so the response must say so instead of looking like nothing happened.
        Assert.Equal(HttpStatusCode.InternalServerError, rotated.StatusCode);
        var body = await rotated.Content.ReadAsStringAsync();
        Assert.Contains("revoked", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(oldToken, body);
        Assert.DoesNotContain(gate.Token, body);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", oldToken);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/rooms")).StatusCode);
        using var replay = new HttpRequestMessage(HttpMethod.Get, "/api/rooms");
        replay.Headers.Add("Cookie", cookie);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(replay)).StatusCode);
    }

    [Fact]
    public async Task IssueSession_KeepsTheStoreBounded_AndAlwaysSucceedsPastTheCap()
    {
        await using var factory = CreateHost();
        var gate = factory.Services.GetRequiredService<AccessGate>();

        // A re-authentication loop may issue more sessions than the cap; the store must not grow with it.
        var sessions = Enumerable.Range(0, AccessGate.MaxLiveSessions + 5)
            .Select(_ => gate.IssueSession())
            .ToList();

        Assert.Equal(AccessGate.MaxLiveSessions, gate.LiveSessionCount);
        Assert.True(gate.IsValidSession(sessions[^1]), "the sign-in that hit the cap keeps its own session");
    }

    /// <summary>Signs in through a single-use login code and returns the raw "name=value" cookie the browser received.</summary>
    private static async Task<string> SignInAsync(WebApplicationFactory<Program> factory, HttpClient client)
    {
        var code = factory.Services.GetRequiredService<AccessGate>().IssueLoginCode();
        var login = await client.GetAsync($"/auth/login?code={Uri.EscapeDataString(code)}");
        Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
        return Assert.Single(login.Headers.GetValues("Set-Cookie")).Split(';')[0];
    }

    private static async Task<HttpResponseMessage> GetWithCookieAsync(HttpClient client, string cookie)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/rooms");
        request.Headers.Add("Cookie", cookie);
        return await client.SendAsync(request);
    }

    private static async Task<HttpResponseMessage> RotateTokenAsync(HttpClient client, string bearerToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/system/rotate-token");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        return await client.SendAsync(request);
    }

    // ---------------------------------------------------------------- helpers

    private string DbPath => Path.Combine(_root, "mafbot.db");

    private string KeysPath => Path.Combine(_root, "keys");

    private WebApplicationFactory<Program> CreateHost(
        IDictionary<string, string?>? settings = null,
        IPAddress? remoteIp = null,
        Action<IServiceCollection>? configureServices = null,
        string? environment = null) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            if (environment is not null)
            {
                builder.UseEnvironment(environment);
            }

            builder.UseSetting("ConnectionStrings:DefaultConnection", $"Data Source={DbPath}");
            builder.UseSetting("DataProtection:KeysPath", KeysPath);
            foreach (var (key, value) in settings ?? new Dictionary<string, string?>())
            {
                if (value is not null)
                {
                    builder.UseSetting(key, value);
                }
            }

            builder.ConfigureServices(services =>
            {
                if (remoteIp is not null)
                {
                    services.AddSingleton<IStartupFilter>(new RemoteIpStartupFilter(remoteIp));
                }

                configureServices?.Invoke(services);
            });
        });

    /// <summary>TestServer has no remote address; simulate one before the app pipeline runs.</summary>
    private sealed class RemoteIpStartupFilter(IPAddress remoteIp) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, nextMiddleware) =>
            {
                context.Connection.RemoteIpAddress = remoteIp;
                return nextMiddleware(context);
            });
            next(app);
        };
    }

    /// <summary>Fails only the rotation audit write; seeding and every other save still work.</summary>
    private sealed class AuditFailingDbContext(DbContextOptions<AsterlyDbContext> options) : AsterlyDbContext(options)
    {
        public override Task<int> SaveChangesAsync(CancellationToken cancellationToken = default) =>
            ChangeTracker.Entries<AuditEntry>().Any(e =>
                e.State == EntityState.Added && e.Entity.Action == "auth.token_rotated")
                ? throw new InvalidOperationException("the audit table is unavailable")
                : base.SaveChangesAsync(cancellationToken);
    }

    private sealed class RecordingOrchestrator : IGroupChatOrchestrator
    {
        public string? LastClientIp { get; private set; }

        public IAsyncEnumerable<OrchestratorEvent> RunRoomTurnAsync(Guid roomId, string userMessage, CancellationToken ct = default, bool replaceActiveRun = false, string senderName = "User") =>
            throw new NotSupportedException();

        public Task<bool> ResolveApprovalAsync(Guid approvalId, bool approved, string? comment, CancellationToken ct = default, string? clientIp = null)
        {
            LastClientIp = clientIp;
            return Task.FromResult(false);
        }

        public bool CancelRoomRun(Guid roomId) => false;
    }
}
