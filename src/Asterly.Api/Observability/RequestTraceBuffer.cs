using System.Collections.Concurrent;
using System.Diagnostics;

namespace Asterly.Api;

/// <summary>One finished API request.</summary>
public sealed record RequestTrace(
    DateTimeOffset StartedAt,
    string Method,
    string Path,
    int? StatusCode,
    double DurationMs,
    string TraceId);

/// <summary>The start time and duration of a request, kept for the latency trend without a path or status.</summary>
public sealed record LatencySample(DateTimeOffset StartedAt, double DurationMs);

/// <summary>
/// Keeps the most recent finished API requests (method, path without query, status, duration) in memory, taken from
/// the ASP.NET Core server activities, so the Settings dashboard can show recent traffic without a tracing backend.
/// Requests to the observability endpoints themselves are left out.
/// </summary>
public sealed class RequestTraceBuffer : IHostedService, IDisposable
{
    public const int Capacity = 200;

    /// <summary>
    /// How long latency samples survive for the trend chart. The request table above only keeps the last
    /// <see cref="Capacity"/> requests, which over a busy day covers a few minutes; the samples are two fields each,
    /// so a wider window costs memory instead of cutting the range short.
    /// </summary>
    public static readonly TimeSpan LatencyRetention = TimeSpan.FromHours(24);

    /// <summary>Upper bound on retained samples, so a traffic spike cannot grow the window unbounded.</summary>
    public const int LatencyCapacity = 20_000;

    private const string ObservabilityPrefix = "/api/observability";

    private readonly ConcurrentQueue<RequestTrace> _items = new();
    private readonly ConcurrentQueue<LatencySample> _samples = new();
    private readonly ActivityListener _listener;

    public RequestTraceBuffer()
    {
        _listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Microsoft.AspNetCore",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = OnStopped,
        };
        ActivitySource.AddActivityListener(_listener);
    }

    private void OnStopped(Activity activity)
    {
        if (activity.Kind != ActivityKind.Server)
        {
            return;
        }

        var path = activity.GetTagItem("url.path") as string;
        if (path is null || !path.StartsWith("/api", StringComparison.Ordinal) ||
            path.StartsWith(ObservabilityPrefix, StringComparison.Ordinal))
        {
            return;
        }

        var startedAt = new DateTimeOffset(activity.StartTimeUtc, TimeSpan.Zero);
        var durationMs = activity.Duration.TotalMilliseconds;
        _items.Enqueue(new RequestTrace(
            startedAt,
            activity.GetTagItem("http.request.method") as string ?? "?",
            path,
            activity.GetTagItem("http.response.status_code") is int status ? status : null,
            durationMs,
            activity.TraceId.ToString()));
        while (_items.Count > Capacity && _items.TryDequeue(out _))
        {
        }

        _samples.Enqueue(new LatencySample(startedAt, durationMs));
        while (_samples.Count > LatencyCapacity && _samples.TryDequeue(out _))
        {
        }
    }

    /// <summary>The requests that started at or after <paramref name="since"/>, newest first.</summary>
    public IReadOnlyList<RequestTrace> Recent(DateTimeOffset? since, int limit) =>
        [.. _items.Where(t => since is null || t.StartedAt >= since).OrderByDescending(t => t.StartedAt).Take(limit)];

    /// <summary>Every retained latency sample, including ones older than the requested window (the bucketing filters them).</summary>
    public IReadOnlyList<LatencySample> Samples() => [.. _samples];

    /// <summary>The oldest retained latency sample, or null when nothing has been recorded yet.</summary>
    public DateTimeOffset? OldestSample => _samples.TryPeek(out var oldest) ? oldest.StartedAt : null;

    /// <summary>Whether the retention window ends before <paramref name="since"/>, so a range is only partly covered.</summary>
    public bool IsPartialFor(DateTimeOffset since) => OldestSample is null || OldestSample > since;

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public void Dispose() => _listener.Dispose();
}
