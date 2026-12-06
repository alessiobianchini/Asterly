using System.Collections.Concurrent;
using System.Diagnostics;

namespace MAFBot.Api;

/// <summary>One finished API request.</summary>
public sealed record RequestTrace(
    DateTimeOffset StartedAt,
    string Method,
    string Path,
    int? StatusCode,
    double DurationMs,
    string TraceId);

/// <summary>
/// Keeps the most recent finished API requests (method, path without query, status, duration) in memory, taken from
/// the ASP.NET Core server activities, so the Settings dashboard can show recent traffic without a tracing backend.
/// Requests to the observability endpoints themselves are left out.
/// </summary>
public sealed class RequestTraceBuffer : IHostedService, IDisposable
{
    public const int Capacity = 200;
    private const string ObservabilityPrefix = "/api/observability";

    private readonly ConcurrentQueue<RequestTrace> _items = new();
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

        _items.Enqueue(new RequestTrace(
            new DateTimeOffset(activity.StartTimeUtc, TimeSpan.Zero),
            activity.GetTagItem("http.request.method") as string ?? "?",
            path,
            activity.GetTagItem("http.response.status_code") is int status ? status : null,
            activity.Duration.TotalMilliseconds,
            activity.TraceId.ToString()));
        while (_items.Count > Capacity && _items.TryDequeue(out _))
        {
        }
    }

    /// <summary>The requests that started at or after <paramref name="since"/>, newest first.</summary>
    public IReadOnlyList<RequestTrace> Recent(DateTimeOffset? since, int limit) =>
        [.. _items.Where(t => since is null || t.StartedAt >= since).OrderByDescending(t => t.StartedAt).Take(limit)];

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public void Dispose() => _listener.Dispose();
}
