using System.Globalization;
using Asterly.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Asterly.Api.Endpoints;

/// <summary>
/// Read-only data for the Settings → Observability dashboard: metric totals since start, recent API requests and a
/// filtered tail of the API log file. Everything is local and in memory or from the log file; nothing is stored.
/// </summary>
public static class ObservabilityEndpoints
{
    private const int DefaultTraceLimit = 50;
    private const int MaxTraceLimit = RequestTraceBuffer.Capacity;
    private const int DefaultLogLimit = 100;
    private static readonly TimeSpan DefaultSeriesWindow = TimeSpan.FromMinutes(15);
    private static readonly string[] ApiLogFileNames = ["api.log.1", "api.log"];

    public static void MapObservabilityEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/observability");

        group.MapGet("/metrics", (RuntimeMetricsSnapshot metrics, ApplicationStartInfo applicationStart) =>
            Results.Ok(new { startedAt = applicationStart.StartedAt, metrics = metrics.Snapshot() }));

        group.MapGet("/traces", (RequestTraceBuffer traces, string? since, int? limit) =>
        {
            if (!TryParseSince(since, out var from))
            {
                return Results.BadRequest(new { error = "since must be an ISO 8601 date and time." });
            }

            return Results.Ok(traces.Recent(from, Math.Clamp(limit ?? DefaultTraceLimit, 1, MaxTraceLimit)));
        });

        group.MapGet("/logs", (
            AsterlyDbContext db,
            IConfiguration configuration,
            string? level,
            string? q,
            string? since,
            int? limit) =>
        {
            if (!TryParseSince(since, out var from))
            {
                return Results.BadRequest(new { error = "since must be an ISO 8601 date and time." });
            }

            var files = SupportBundle.LogFiles(db, configuration)
                .Where(f => ApiLogFileNames.Contains(Path.GetFileName(f), StringComparer.OrdinalIgnoreCase))
                .OrderBy(f => Array.IndexOf(ApiLogFileNames, Path.GetFileName(f).ToLowerInvariant()))
                .ToList();
            var levels = (level ?? string.Empty)
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var entries = LogTail.Read(files, levels, q, from, limit ?? DefaultLogLimit);
            return Results.Ok(new { available = files.Count > 0, entries });
        });

        // Latency trend for the Settings chart: buckets over the requests the buffer still holds.
        group.MapGet("/series", (RequestTraceBuffer traces, string? since, string? until) =>
        {
            if (!TryParseSince(since, out var parsedSince) || !TryParseSince(until, out var parsedUntil))
            {
                return Results.BadRequest(new { error = "since and until must be ISO 8601 date and times." });
            }

            var to = parsedUntil ?? DateTimeOffset.UtcNow;
            var from = parsedSince ?? to - DefaultSeriesWindow;
            if (to <= from)
            {
                return Results.BadRequest(new { error = "until must be after since." });
            }

            var bucket = LatencySeries.AutoBucket(to - from);
            var points = LatencySeries.Bucket(traces.Samples(), from, to, bucket);
            return Results.Ok(new
            {
                from,
                to,
                bucketMs = bucket.TotalMilliseconds,
                oldest = traces.OldestSample,
                partial = traces.IsPartialFor(from),
                points,
            });
        });
    }

    private static bool TryParseSince(string? value, out DateTimeOffset? since)
    {
        since = null;
        if (string.IsNullOrWhiteSpace(value))
        {
            return true;
        }

        if (!DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
        {
            return false;
        }

        since = parsed.ToUniversalTime();
        return true;
    }
}
