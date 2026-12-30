using System.Net;
using System.Text.Encodings.Web;
using System.Threading.RateLimiting;
using Asterly.Api.Data;
using Asterly.Api.Orchestration;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;

namespace Asterly.Api.Security;

/// <summary>
/// Access control for the local API: loopback-only binding and clients, Host check (DNS rebinding),
/// token/cookie authentication with an Origin check (CSRF), security headers, rate limiting and
/// opt-in forwarded headers.
/// </summary>
public static class AccessControl
{
    public const string ChatRateLimitPolicy = "chat";

    /// <summary>
    /// Budget for <c>GET /api/health/ready</c>, which is public (it stays out of <see cref="IsProtectedApi"/>) and
    /// reaches the configured LLM endpoint. Applied by endpoint metadata, so the plain
    /// <c>GET /api/health</c> liveness answer - which runs no probe - is never throttled.
    /// </summary>
    public const string ReadinessRateLimitPolicy = "readiness";

    private const string AllowRemoteKey = RemoteAccessPolicy.AllowRemoteKey;

    private const string ContentSecurityPolicy =
        "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; " +
        "font-src 'self' data:; connect-src 'self'; object-src 'none'; base-uri 'self'; form-action 'self'; frame-ancestors 'none'";

    /// <summary>
    /// Returns an error when <paramref name="urls"/> (';'-separated) binds a non-loopback address
    /// and remote access is not allowed; null when the bindings are acceptable.
    /// </summary>
    public static string? ValidateBindings(string? urls, bool allowRemote, bool hasTrustedProxy = false)
    {
        if (string.IsNullOrWhiteSpace(urls))
        {
            return null;
        }

        if (allowRemote)
        {
            // Remote access carries the single full-access token: plain HTTP on a non-loopback address would send
            // it in clear text, so it needs a TLS binding or a trusted TLS-terminating proxy (#428).
            if (!hasTrustedProxy)
            {
                foreach (var url in urls.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    var isHttp = url.StartsWith("http://", StringComparison.OrdinalIgnoreCase);
                    var isLoopback = Uri.TryCreate(url, UriKind.Absolute, out var parsed) && IsLoopbackHost(parsed.Host);
                    if (isHttp && !isLoopback)
                    {
                        return $"Refusing to listen on '{url}': {AllowRemoteKey} requires HTTPS because the sign-in token would travel " +
                               "in clear text. Bind an https:// address, or put a TLS-terminating reverse proxy in front and list it in " +
                               "ForwardedHeaders:KnownProxies or ForwardedHeaders:KnownNetworks. See docs/configuration.md.";
                    }
                }
            }

            return null;
        }

        foreach (var url in urls.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !IsLoopbackHost(uri.Host))
            {
                return $"Refusing to listen on '{url}': Asterly accepts only loopback addresses (127.0.0.1, ::1, localhost) " +
                       $"unless {AllowRemoteKey} is true.";
            }
        }

        return null;
    }

    internal static void AddAsterlyAccessControl(this WebApplicationBuilder builder, string keysPath)
    {
        var configuration = builder.Configuration;
        var allowRemote = RemoteAccessPolicy.IsAllowed(configuration);

        var kestrelUrls = configuration.GetSection("Kestrel:Endpoints").GetChildren().Select(e => e["Url"]);
        var urls = string.Join(';', new[] { builder.WebHost.GetSetting(WebHostDefaults.ServerUrlsKey), configuration["urls"] }
            .Concat(kestrelUrls)
            .Where(u => !string.IsNullOrWhiteSpace(u)));
        var hasTrustedProxy =
            (configuration.GetSection("ForwardedHeaders:KnownProxies").Get<string[]>() ?? []).Length > 0 ||
            (configuration.GetSection("ForwardedHeaders:KnownNetworks").Get<string[]>() ?? []).Length > 0;
        if (ValidateBindings(urls, allowRemote, hasTrustedProxy) is { } bindingError)
        {
            throw new InvalidOperationException(bindingError);
        }

        builder.Services.AddSingleton(new AccessGate(Path.Combine(keysPath, "access-token")));
        builder.Services.AddSingleton<DeviceTokenStore>();
        builder.Services.AddScoped<RequestCredentialAccessor>();

        var chatPermits = PositiveOr(configuration.GetValue<int?>("RateLimiting:ChatPermitsPerMinute"), 20);
        var apiPermits = PositiveOr(configuration.GetValue<int?>("RateLimiting:ApiPermitsPerMinute"), 300);
        var healthPermits = PositiveOr(configuration.GetValue<int?>("RateLimiting:HealthPermitsPerMinute"), 30);
        builder.Services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.OnRejected = async (context, ct) =>
            {
                var retryAfter = context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var value) ? value : TimeSpan.FromMinutes(1);
                var seconds = Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds));
                context.HttpContext.Response.Headers.RetryAfter = seconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
                await context.HttpContext.Response.WriteAsJsonAsync(new { error = $"Too many requests. Retry in {seconds} s." }, ct);
            };
            options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
                IsProtectedApi(context.Request.Path)
                    ? RateLimitPartition.GetFixedWindowLimiter(ClientKey(context), _ => PerMinute(apiPermits))
                    : RateLimitPartition.GetNoLimiter(string.Empty));
            options.AddPolicy(ChatRateLimitPolicy, context =>
                RateLimitPartition.GetFixedWindowLimiter(ClientKey(context), _ => PerMinute(chatPermits)));
            // #678: readiness is public and reaches the configured LLM endpoint, so it gets its own budget
            // instead of being added to IsProtectedApi (which also gates auth and would 401 a monitor).
            options.AddPolicy(ReadinessRateLimitPolicy, context =>
                RateLimitPartition.GetFixedWindowLimiter(ClientKey(context), _ => PerMinute(healthPermits)));
        });
    }

    /// <summary>Security headers plus loopback/Host checks. Runs before forwarded headers, on the socket peer.</summary>
    internal static void UseAsterlyNetworkGuards(this WebApplication app)
    {
        var allowRemote = RemoteAccessPolicy.IsAllowed(app.Configuration);
        app.Use(async (context, next) =>
        {
            context.Response.OnStarting(() =>
            {
                var headers = context.Response.Headers;
                headers.XContentTypeOptions = "nosniff";
                headers.XFrameOptions = "DENY";
                headers["Referrer-Policy"] = "no-referrer";
                headers.ContentSecurityPolicy = ContentSecurityPolicy;
                headers["Cross-Origin-Opener-Policy"] = "same-origin";
                if (allowRemote && context.Request.IsHttps)
                {
                    headers.StrictTransportSecurity = "max-age=31536000";
                }
                if (context.Request.Path.StartsWithSegments("/api") || context.Request.Path.StartsWithSegments("/auth"))
                {
                    headers.CacheControl = "no-store";
                }

                return Task.CompletedTask;
            });

            if (!allowRemote)
            {
                var remote = context.Connection.RemoteIpAddress;
                if (remote is not null && !IPAddress.IsLoopback(remote.IsIPv4MappedToIPv6 ? remote.MapToIPv4() : remote))
                {
                    await WriteErrorAsync(context, StatusCodes.Status403Forbidden, $"Remote access is disabled ({AllowRemoteKey}).");
                    return;
                }

                if (!IsLoopbackHost(context.Request.Host.Host))
                {
                    await WriteErrorAsync(context, StatusCodes.Status400BadRequest, "Invalid Host header.");
                    return;
                }
            }

            await next();
        });
    }

    /// <summary>X-Forwarded-For/Proto only from the proxies listed in ForwardedHeaders:KnownProxies/KnownNetworks.</summary>
    internal static void UseAsterlyForwardedHeaders(this WebApplication app)
    {
        var proxies = app.Configuration.GetSection("ForwardedHeaders:KnownProxies").Get<string[]>() ?? [];
        var networks = app.Configuration.GetSection("ForwardedHeaders:KnownNetworks").Get<string[]>() ?? [];
        if (proxies.Length == 0 && networks.Length == 0)
        {
            return;
        }

        var options = new ForwardedHeadersOptions { ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto };
        options.KnownProxies.Clear();
        options.KnownIPNetworks.Clear();
        foreach (var proxy in proxies)
        {
            options.KnownProxies.Add(IPAddress.Parse(proxy));
        }

        foreach (var network in networks)
        {
            options.KnownIPNetworks.Add(System.Net.IPNetwork.Parse(network));
        }

        app.UseForwardedHeaders(options);
    }

    /// <summary>Requires the access token (Bearer header or cookie) on /api, except health checks.</summary>
    internal static void UseAsterlyAuthentication(this WebApplication app)
    {
        var allowedOrigins = app.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [];
        app.Use(async (context, next) =>
        {
            if (!IsProtectedApi(context.Request.Path))
            {
                await next();
                return;
            }

            var gate = context.RequestServices.GetRequiredService<AccessGate>();
            var devices = context.RequestServices.GetRequiredService<DeviceTokenStore>();
            var authorization = context.Request.Headers.Authorization.ToString();
            RequestCredential? credential = null;
            if (authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                var candidate = authorization["Bearer ".Length..].Trim();
                if (gate.IsValid(candidate))
                {
                    credential = RequestCredential.Owner;
                }
                else
                {
                    var device = devices.Authenticate(candidate);
                    if (device.Status == DeviceAuthStatus.Valid)
                    {
                        credential = new RequestCredential(device.Id, device.Label);
                    }
                    else
                    {
                        await AuditRejectedDeviceTokenAsync(context, devices, device);
                    }
                }
            }
            else if (TryGetSessionCredential(context.Request, gate, devices, out var sessionCredential))
            {
                // The cookie is ambient: a state-changing request must come from this app's own pages.
                if (!HttpMethods.IsGet(context.Request.Method) &&
                    !HttpMethods.IsHead(context.Request.Method) &&
                    !HttpMethods.IsOptions(context.Request.Method) &&
                    !IsSameOriginRequest(context.Request, allowedOrigins, app.Environment.IsDevelopment()))
                {
                    await WriteErrorAsync(context, StatusCodes.Status403Forbidden, "Cross-site request blocked.");
                    return;
                }

                credential = sessionCredential;
            }

            if (credential is null)
            {
                await WriteErrorAsync(
                    context,
                    StatusCodes.Status401Unauthorized,
                    "Authentication required. Open Asterly from the tray icon, or sign in at /auth/login.");
                return;
            }

            // Default deny (issue 1007): managing access is the owner's alone, whatever the endpoint checks. A stolen
            // device could otherwise mint itself a second token or rotate the owner's.
            if (!credential.IsOwner && RequiresOwner(context.Request.Path))
            {
                await AuditOwnerOnlyDenialAsync(context, devices, credential);
                await WriteErrorAsync(
                    context,
                    StatusCodes.Status403Forbidden,
                    "A device token cannot manage access tokens. Sign in with the owner token.");
                return;
            }

            context.RequestServices.GetRequiredService<RequestCredentialAccessor>().Current = credential;
            if (credential.DeviceId is not { } deviceId)
            {
                await next();
                return;
            }

            // A request made with a device credential ends when that device is revoked or expires, streams included.
            devices.TryGetActive(deviceId, out _, out var expiresAt);
            var original = context.RequestAborted;
            using var tracked = devices.Track(deviceId, expiresAt, original);
            context.RequestAborted = tracked.Token;
            try
            {
                await next();
            }
            finally
            {
                context.RequestAborted = original;
            }
        });
    }

    /// <summary>Paths only the owner credential may call: access-token management and owner-token rotation.</summary>
    private static bool RequiresOwner(PathString path) =>
        path.StartsWithSegments("/api/system/access-tokens") || path.StartsWithSegments("/api/system/rotate-token");

    /// <summary>
    /// Second line of defence for the owner-only endpoints: refuses unless the middleware recorded the owner credential.
    /// A missing credential counts as not the owner.
    /// </summary>
    internal static IResult? DenyUnlessOwner(HttpContext context) =>
        context.RequestServices.GetRequiredService<RequestCredentialAccessor>().Current is { IsOwner: true }
            ? null
            : Results.Json(
                new { error = "A device token cannot manage access tokens. Sign in with the owner token." },
                statusCode: StatusCodes.Status403Forbidden);

    /// <summary>
    /// A revoked or expired device token was presented. One audit entry a minute per token (never the token or its
    /// hash); a database failure here must not change the 401.
    /// </summary>
    private static Task AuditRejectedDeviceTokenAsync(HttpContext context, DeviceTokenStore devices, DeviceAuthResult result) =>
        result.Status is DeviceAuthStatus.Revoked or DeviceAuthStatus.Expired
            ? AuditDeviceRefusalAsync(
                context,
                devices,
                "auth.device_token_rejected",
                result.Id,
                deviceLabel: null,
                $"A {result.Status.ToString().ToLowerInvariant()} device token was refused (label '{result.Label}'). The token value is never logged.")
            : Task.CompletedTask;

    /// <summary>
    /// A working device token called an owner-only path: what a stolen device does to mint itself a second token. One
    /// audit entry a minute per device; the request path is not recorded because the caller chooses its text.
    /// </summary>
    private static Task AuditOwnerOnlyDenialAsync(HttpContext context, DeviceTokenStore devices, RequestCredential credential) =>
        credential.DeviceId is { } deviceId
            ? AuditDeviceRefusalAsync(
                context,
                devices,
                "auth.owner_only_denied",
                deviceId,
                credential.DeviceLabel,
                "A device token was refused by an endpoint that manages access tokens and is reserved to the owner.")
            : Task.CompletedTask;

    private static async Task AuditDeviceRefusalAsync(
        HttpContext context,
        DeviceTokenStore devices,
        string action,
        Guid deviceId,
        string? deviceLabel,
        string detail)
    {
        if (!devices.ShouldAuditRejection(deviceId, action))
        {
            return;
        }

        try
        {
            await using var scope = context.RequestServices.GetRequiredService<IServiceScopeFactory>().CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
            var entry = AuditLog.Create(
                action,
                roomId: null,
                botName: null,
                target: $"device-token:{deviceId}",
                outcome: "denied",
                detail: detail,
                clientIp: context.Connection.RemoteIpAddress?.ToString());
            entry.DeviceLabel = deviceLabel;
            db.AuditEntries.Add(entry);
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(AccessControl).FullName!)
                .LogWarning(ex, "A refused device request could not be audited ({Action}).", action);
        }
    }

    internal static void MapAuthEndpoints(this WebApplication app)
    {
        app.MapGet("/auth/login", (string? code, string? returnUrl, AccessGate gate, HttpContext context) =>
        {
            if (gate.TryRedeemLoginCode(code))
            {
                AppendSessionCookie(context, gate);
                return Results.Redirect(IsLocalPath(returnUrl) ? returnUrl! : "/");
            }

            return LoginPage(code is null ? null : "This sign-in link has expired or was already used.", StatusCodes.Status200OK, returnUrl);
        }).RequireRateLimiting(ChatRateLimitPolicy);

        app.MapPost("/auth/login", async (AccessGate gate, DeviceTokenStore devices, HttpContext context) =>
        {
            // The token must not be posted in clear text from another machine (#428).
            var peer = context.Connection.RemoteIpAddress;
            if (!context.Request.IsHttps && peer is not null &&
                !IPAddress.IsLoopback(peer.IsIPv4MappedToIPv6 ? peer.MapToIPv4() : peer))
            {
                return LoginPage("Sign-in from another machine requires HTTPS. See docs/configuration.md (remote access).", StatusCodes.Status400BadRequest);
            }

            var form = await context.Request.ReadFormAsync(context.RequestAborted);
            // A form field, so the destination the user arrived with survives the manual token entry (#715).
            var returnUrl = form["returnUrl"].ToString();
            var token = form["token"].ToString().Trim();
            if (gate.IsValid(token))
            {
                AppendSessionCookie(context, gate);
                return Results.Redirect(IsLocalPath(returnUrl) ? returnUrl : "/");
            }

            // A device token signs in like the owner token, but its session remembers which device made it (issue 1007).
            var device = devices.Authenticate(token);
            if (device.Status == DeviceAuthStatus.Valid)
            {
                AppendSessionCookie(context, gate, device.Id);
                return Results.Redirect(IsLocalPath(returnUrl) ? returnUrl : "/");
            }

            await AuditRejectedDeviceTokenAsync(context, devices, device);

            return LoginPage("Invalid access token.", StatusCodes.Status401Unauthorized, returnUrl);
        }).DisableAntiforgery().RequireRateLimiting(ChatRateLimitPolicy);

        // Names the folder that holds the access-token file, for the sign-in screen. Local peers only: the path is
        // not shown to another machine.
        app.MapGet("/auth/info", (AccessGate gate, HttpContext context) =>
        {
            var peer = context.Connection.RemoteIpAddress;
            var isLocal = peer is null || IPAddress.IsLoopback(peer.IsIPv4MappedToIPv6 ? peer.MapToIPv4() : peer);
            return Results.Ok(new { keysFolder = isLocal ? Path.GetDirectoryName(gate.TokenPath) : null });
        });

        app.MapPost("/auth/logout", (AccessGate gate, HttpContext context) =>
        {
            // Revocation is server-side: deleting the cookie only stops this browser, while a copied value keeps
            // working until its session is dropped (issue 586).
            gate.RevokeSession(SessionCookieValue(context));
            context.Response.Cookies.Delete(AccessGate.CookieName, new CookieOptions { Path = "/" });
            context.Response.Cookies.Delete(AccessGate.LegacyCookieName, new CookieOptions { Path = "/" });
            return Results.NoContent();
        });
    }

    /// <summary>
    /// POST /api/system/rotate-token: replaces the access token and revokes every browser session, so a value that
    /// was copied out of a backup or a screen share stops granting access without a restart (issue 586).
    /// </summary>
    internal static void MapAccessTokenRotationEndpoint(this WebApplication app) =>
        app.MapPost("/api/system/rotate-token", async (AccessGate gate, DeviceTokenStore devices, AsterlyDbContext db, HttpContext context, ILoggerFactory loggerFactory, CancellationToken ct) =>
        {
            if (DenyUnlessOwner(context) is { } denied)
            {
                return denied;
            }

            gate.RotateToken();

            // Rotation keeps its meaning, every bearer and session stops, so device tokens go too. They are denied in
            // memory even if recording it fails; the operator is told, because a restart could bring them back.
            var devicesNotRecorded = false;
            try
            {
                await devices.RevokeAllAsync(CancellationToken.None);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                devicesNotRecorded = true;
                loggerFactory.CreateLogger(typeof(AccessControl).FullName!)
                    .LogError(ex, "The access token was rotated but the device tokens could not be marked revoked.");
            }

            // The rotation already happened, so a failed audit write must not turn into a 500: that would tell the
            // operator nothing was revoked while every browser and bearer holder had just been signed out.
            try
            {
                db.AuditEntries.Add(AuditLog.Create(
                    "auth.token_rotated",
                    roomId: null,
                    botName: null,
                    target: "access-token",
                    outcome: "success",
                    detail: "The access token was replaced and every browser session was revoked. The token value is never logged.",
                    clientIp: context.Connection.RemoteIpAddress?.ToString()));
                await db.SaveChangesAsync(ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                loggerFactory.CreateLogger(typeof(AccessControl).FullName!)
                    .LogError(ex, "The access token was rotated but the audit entry could not be saved.");
                return Results.Problem(
                    "The access token was rotated and every browser session was revoked, but the audit entry could not be saved. " +
                    "Sign in again from the tray icon to get a working token.",
                    statusCode: StatusCodes.Status500InternalServerError);
            }

            if (devicesNotRecorded)
            {
                return Results.Problem(
                    "The access token was rotated and every device token is refused now, but the revocation of the device tokens could not be saved. " +
                    "Revoke them again from Settings, Devices, before restarting Asterly.",
                    statusCode: StatusCodes.Status500InternalServerError);
            }

            return Results.Ok(new { sessionsRevoked = true });
        });

    /// <summary>True for a path on this origin ("/x"), never for "//host" or "/\host", which browsers treat as another site.</summary>
    private static bool IsLocalPath(string? url) =>
        url is ['/'] || url is ['/', not ('/' or '\\'), ..];

    /// <summary>
    /// A valid session cookie, and who created it. A device's session also needs that device to be active now, so a
    /// token that expired or was revoked cannot keep a browser signed in.
    /// </summary>
    private static bool TryGetSessionCredential(HttpRequest request, AccessGate gate, DeviceTokenStore devices, out RequestCredential? credential)
    {
        foreach (var name in new[] { AccessGate.CookieName, AccessGate.LegacyCookieName })
        {
            if (request.Cookies.TryGetValue(name, out var value) && gate.TryGetSession(value, out var deviceId))
            {
                if (deviceId is null)
                {
                    credential = RequestCredential.Owner;
                    return true;
                }

                if (devices.TryGetActive(deviceId.Value, out var label, out _))
                {
                    credential = new RequestCredential(deviceId, label);
                    return true;
                }
            }
        }

        credential = null;
        return false;
    }

    private static string? SessionCookieValue(HttpContext context) =>
        context.Request.Cookies.TryGetValue(AccessGate.CookieName, out var current) ? current :
        context.Request.Cookies.TryGetValue(AccessGate.LegacyCookieName, out var legacy) ? legacy : null;

    private static void AppendSessionCookie(HttpContext context, AccessGate gate, Guid? deviceId = null) =>
        context.Response.Cookies.Append(AccessGate.CookieName, gate.IssueSession(deviceId), new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Strict,
            Secure = context.Request.IsHttps,
            Path = "/",
            IsEssential = true,
            Expires = DateTimeOffset.UtcNow.Add(AccessGate.SessionLifetime)
        });

    private static IResult LoginPage(string? error, int statusCode, string? returnUrl = null)
    {
        var errorHtml = error is null ? string.Empty : $"<p role=\"alert\"><strong>{HtmlEncoder.Default.Encode(error)}</strong></p>";
        // The destination survives the manual token entry (#715). IsLocalPath drops anything a browser would read as
        // another site, and the attribute is encoded and double-quoted so the value cannot escape the input tag.
        var returnUrlHtml = IsLocalPath(returnUrl)
            ? $"<input type=\"hidden\" name=\"returnUrl\" value=\"{HtmlEncoder.Default.Encode(returnUrl!)}\">"
            : string.Empty;
        var html = $$"""
            <!doctype html>
            <html lang="en">
            <head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1"><title>Sign in - Asterly</title></head>
            <body>
            <main>
            <h1>Sign in to Asterly</h1>
            {{errorHtml}}
            <p>Open Asterly from the tray icon to sign in automatically, or paste the access token stored in the
            <code>access-token</code> file of the Asterly keys folder (next to the database).</p>
            <form method="post" action="/auth/login">
            {{returnUrlHtml}}
            <label for="token">Access token</label>
            <input id="token" name="token" type="password" autocomplete="off" required autofocus>
            <button type="submit">Sign in</button>
            </form>
            </main>
            </body>
            </html>
            """;
        return Results.Content(html, "text/html; charset=utf-8", statusCode: statusCode);
    }

    private static bool IsSameOriginRequest(HttpRequest request, IReadOnlyCollection<string> allowedOrigins, bool isDevelopment)
    {
        var origin = request.Headers.Origin.ToString();
        if (string.IsNullOrEmpty(origin))
        {
            // Old clients without Origin: rely on Fetch Metadata when present.
            return !string.Equals(request.Headers["Sec-Fetch-Site"].ToString(), "cross-site", StringComparison.OrdinalIgnoreCase);
        }

        var self = $"{request.Scheme}://{request.Host}";
        if (string.Equals(origin, self, StringComparison.OrdinalIgnoreCase) ||
            allowedOrigins.Contains(origin, StringComparer.OrdinalIgnoreCase))
        {
            return true;
        }

        return isDevelopment &&
               Uri.TryCreate(origin, UriKind.Absolute, out var originUri) &&
               IsLoopbackHost(originUri.Host);
    }

    private static bool IsProtectedApi(PathString path) =>
        path.StartsWithSegments("/api") && !path.StartsWithSegments("/api/health");

    private static bool IsLoopbackHost(string host)
    {
        var trimmed = host.Trim('[', ']');
        return string.Equals(trimmed, "localhost", StringComparison.OrdinalIgnoreCase) ||
               (IPAddress.TryParse(trimmed, out var address) && IPAddress.IsLoopback(address));
    }

    private static string ClientKey(HttpContext context) => context.Connection.RemoteIpAddress?.ToString() ?? "local";

    private static FixedWindowRateLimiterOptions PerMinute(int permits) => new()
    {
        PermitLimit = permits,
        Window = TimeSpan.FromMinutes(1),
        QueueLimit = 0
    };

    private static int PositiveOr(int? value, int fallback) => value is > 0 ? value.Value : fallback;

    private static Task WriteErrorAsync(HttpContext context, int statusCode, string error)
    {
        context.Response.StatusCode = statusCode;
        return context.Response.WriteAsJsonAsync(new { error });
    }
}
