using System.Diagnostics;
using System.Reflection;
using System.Text.RegularExpressions;
using MAFBot.Api.Data;
using MAFBot.Api.Orchestration;
using Microsoft.EntityFrameworkCore;

namespace MAFBot.Api;

/// <summary>
/// Correlation ids for requests (X-Correlation-Id, also a log scope) and the extended readiness check.
/// </summary>
internal static partial class Observability
{
    public const string CorrelationHeader = "X-Correlation-Id";
    private static readonly DateTimeOffset StartedAt = DateTimeOffset.UtcNow;

    private static readonly string Version =
        typeof(Observability).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? typeof(Observability).Assembly.GetName().Version?.ToString()
        ?? "unknown";

    [GeneratedRegex("^[A-Za-z0-9._-]{1,64}$")]
    private static partial Regex CorrelationIdRegex();

    /// <summary>Accepts a well-formed incoming X-Correlation-Id or creates one; echoes it and adds it to the log scope.</summary>
    public static void UseMafBotCorrelationId(this WebApplication app)
    {
        var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("MAFBot.Requests");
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

    /// <summary>Database, keyring (encrypt/decrypt round trip), active runs, version and uptime. 503 when not ready.</summary>
    public static void MapReadinessEndpoint(this WebApplication app) =>
        app.MapGet("/api/health/ready", async (
            MafBotDbContext db,
            SecretProtector protector,
            InMemoryRunRegistry runs,
            CancellationToken ct) =>
        {
            var database = await db.Database.CanConnectAsync(ct) ? "connected" : "disconnected";
            var keyring = KeyringStatus(protector);
            var ready = database == "connected" && keyring == "ok";
            var body = new
            {
                status = ready ? "ready" : "unready",
                database,
                keyring,
                activeRuns = runs.ActiveRunCount,
                version = Version,
                uptimeSeconds = (long)(DateTimeOffset.UtcNow - StartedAt).TotalSeconds
            };
            return ready ? Results.Ok(body) : Results.Json(body, statusCode: StatusCodes.Status503ServiceUnavailable);
        });

    private static string KeyringStatus(SecretProtector protector)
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
