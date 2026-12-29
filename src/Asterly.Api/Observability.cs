using System.Diagnostics;
using System.Reflection;
using System.Text.RegularExpressions;
using Asterly.Api.Agents;
using Asterly.Api.Data;
using Asterly.Api.Orchestration;
using Asterly.Api.Security;
using Microsoft.EntityFrameworkCore;

namespace Asterly.Api;

internal sealed record ApplicationStartInfo(DateTimeOffset StartedAt)
{
    internal static ApplicationStartInfo CaptureFromCurrentProcess() =>
        new(Process.GetCurrentProcess().StartTime.ToUniversalTime());
}

/// <summary>
/// Correlation ids for requests (X-Correlation-Id, also a log scope) and the extended readiness check.
/// </summary>
internal static partial class Observability
{
    public const string CorrelationHeader = "X-Correlation-Id";
    /// <summary>The probe verdict for an endpoint whose host <c>Llm:AllowedEndpointHosts</c> does not allow (issue 1004).</summary>
    internal const string BlockedByPolicy = "blocked_by_policy";

    public const string HealthProbeClientName = "Asterly.HealthProbe";
    internal static readonly TimeSpan HealthProbeTimeout = TimeSpan.FromSeconds(2);

    /// <summary>When this process started, for dashboards that show counts "since start".</summary>
    internal static DateTimeOffset ProcessStartedAt =>
        Process.GetCurrentProcess().StartTime.ToUniversalTime();

    internal static readonly string VersionString =
        typeof(Observability).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? typeof(Observability).Assembly.GetName().Version?.ToString()
        ?? "unknown";

    [GeneratedRegex("^[A-Za-z0-9._-]{1,64}$")]
    private static partial Regex CorrelationIdRegex();

    /// <summary>Accepts a well-formed incoming X-Correlation-Id or creates one; echoes it and adds it to the log scope.</summary>
    public static void UseAsterlyCorrelationId(this WebApplication app)
    {
        var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Asterly.Requests");
        app.Use(async (context, next) =>
        {
            var incoming = context.Request.Headers[CorrelationHeader].ToString();
            var correlationId = CorrelationIdRegex().IsMatch(incoming)
                ? incoming
                : Activity.Current?.TraceId.ToString() ?? Guid.NewGuid().ToString("N");

            context.TraceIdentifier = correlationId;
            context.Response.Headers[CorrelationHeader] = correlationId;
            using (logger.BeginScope(new Dictionary<string, object> { ["CorrelationId"] = correlationId }))
            {
                await next();
            }
        });
    }

    /// <summary>
    /// Database, keyring (encrypt/decrypt round trip), active runs, version and uptime. 503 when not ready.
    /// The three dependency checks are cached for <see cref="ReadinessProbeCache.Ttl"/> (#678) and the route has its
    /// own per-client budget, so polling it cannot flood the LLM endpoint with HEAD probes.
    /// </summary>
    public static void MapReadinessEndpoint(this WebApplication app) =>
        app.MapGet("/api/health/ready", async (
            AsterlyDbContext db,
            SecretProtector protector,
            InMemoryRunRegistry runs,
            IHttpClientFactory httpClientFactory,
            IConfiguration configuration,
            ApplicationStartInfo applicationStart,
            TimeProvider timeProvider,
            ReadinessProbeCache readinessCache,
            CancellationToken ct) =>
        {
            var verdict = await readinessCache.GetAsync(
                async token =>
                {
                    var database = await db.Database.CanConnectAsync(token) ? "connected" : "disconnected";
                    // With no database the endpoint list cannot be read, so the probe is skipped instead of
                    // throwing: readiness must still answer 503 with "not_checked" (behaviour kept from #678).
                    var llmEndpoint = database == "connected"
                        ? await LlmEndpointStatusAsync(db, httpClientFactory, configuration, token)
                        : "not_checked";
                    return new ReadinessVerdict(database, KeyringStatus(protector), llmEndpoint);
                },
                ct);
            var ready = verdict.IsReady;
            var body = new
            {
                status = ready ? "ready" : "unready",
                verdict.Database,
                verdict.Keyring,
                verdict.LlmEndpoint,
                activeRuns = runs.ActiveRunCount,
                version = VersionString,
                uptimeSeconds = (long)(timeProvider.GetUtcNow() - applicationStart.StartedAt).TotalSeconds
            };
            return ready ? Results.Ok(body) : Results.Json(body, statusCode: StatusCodes.Status503ServiceUnavailable);
        }).RequireRateLimiting(AccessControl.ReadinessRateLimitPolicy);

    private static async Task<string> LlmEndpointStatusAsync(
        AsterlyDbContext db,
        IHttpClientFactory httpClientFactory,
        IConfiguration configuration,
        CancellationToken ct)
    {
        var baseUrl = await db.LlmEndpoints
            .OrderByDescending(endpoint => endpoint.IsDefault)
            .ThenBy(endpoint => endpoint.Name)
            .Select(endpoint => endpoint.BaseUrl)
            .FirstOrDefaultAsync(ct);
        return await ProbeLlmEndpointAsync(baseUrl, httpClientFactory, ct, configuration);
    }

    /// <summary>HEAD probe of an LLM base URL: "reachable" (any HTTP answer), "unreachable" or "not_configured".</summary>
    internal static async Task<string> ProbeLlmEndpointAsync(
        string? baseUrl,
        IHttpClientFactory httpClientFactory,
        CancellationToken ct,
        IConfiguration? policy = null)
    {
        if (string.IsNullOrWhiteSpace(baseUrl) ||
            !Uri.TryCreate(baseUrl, UriKind.Absolute, out var endpointUri) ||
            (endpointUri.Scheme != Uri.UriSchemeHttp && endpointUri.Scheme != Uri.UriSchemeHttps))
        {
            return "not_configured";
        }

        // Issue 1004: a host the machine policy does not allow is never contacted, not even by a probe.
        if (!LlmEndpointPolicy.Evaluate(policy, baseUrl).Allowed)
        {
            return BlockedByPolicy;
        }

        var probeUri = new UriBuilder(endpointUri)
        {
            UserName = string.Empty,
            Password = string.Empty,
            Query = string.Empty,
            Fragment = string.Empty
        }.Uri;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(HealthProbeTimeout);
        using var request = new HttpRequestMessage(HttpMethod.Head, probeUri);

        try
        {
            using var client = httpClientFactory.CreateClient(HealthProbeClientName);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            return "reachable";
        }
        catch (HttpRequestException)
        {
            return "unreachable";
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return "unreachable";
        }
    }

    /// <summary>
    /// Authenticated probe of an LLM endpoint: GET /models with Bearer token (if apiKey provided).
    /// For keyless local endpoints (Ollama, LM Studio), sends request without Authorization header.
    /// Returns: "reachable" (200, or 404/405 when the endpoint does not implement /models), "credentials_rejected" (401/403), "unreachable" (network error or other non-2xx), or "not_configured".
    /// Never logs or exposes the API key.
    /// </summary>
    internal static async Task<string> ProbeLlmEndpointAuthAsync(
        string? baseUrl,
        string? apiKey,
        IHttpClientFactory httpClientFactory,
        CancellationToken ct,
        IConfiguration? policy = null)
    {
        if (string.IsNullOrWhiteSpace(baseUrl) ||
            !Uri.TryCreate(baseUrl, UriKind.Absolute, out var endpointUri) ||
            (endpointUri.Scheme != Uri.UriSchemeHttp && endpointUri.Scheme != Uri.UriSchemeHttps))
        {
            return "not_configured";
        }

        if (!LlmEndpointPolicy.Evaluate(policy, baseUrl).Allowed)
        {
            return BlockedByPolicy;
        }

        var modelsUri = new UriBuilder(endpointUri)
        {
            Path = endpointUri.AbsolutePath.TrimEnd('/') + "/models",
            UserName = string.Empty,
            Password = string.Empty,
            Query = string.Empty,
            Fragment = string.Empty
        }.Uri;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(HealthProbeTimeout);
        using var request = new HttpRequestMessage(HttpMethod.Get, modelsUri);

        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", apiKey);
        }

        try
        {
            using var client = httpClientFactory.CreateClient(HealthProbeClientName);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);

            return response.StatusCode switch
            {
                System.Net.HttpStatusCode.OK => "reachable",
                // 404/405: endpoint is up, it just does not implement /models (common for local servers).
                System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.MethodNotAllowed => "reachable",
                System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden => "credentials_rejected",
                _ => "unreachable"
            };
        }
        catch (HttpRequestException)
        {
            return "unreachable";
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return "unreachable";
        }
    }

    internal static string KeyringStatus(SecretProtector protector)
    {
        const string probe = "mafbot-health-probe";
        try
        {
            return protector.Unprotect(protector.Protect(probe)) == probe ? "ok" : "unavailable";
        }
        catch (Exception)
        {
            return "unavailable";
        }
    }
}
