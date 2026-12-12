namespace Asterly.Api;

/// <summary>One bucket of the latency time series: how many requests it holds and their p50/p95 in milliseconds.</summary>
public sealed record LatencyPoint(DateTimeOffset BucketStart, int Count, double? P50, double? P95);

/// <summary>
/// Turns finished API requests into a time series of latency percentiles, so the Settings dashboard can show a trend
/// instead of only totals. Buckets are aligned to the Unix epoch and left-closed/right-open, and the series is capped
/// at <see cref="MaxPoints"/> so the browser draws a bounded number of samples. Pure: it never reads a clock.
/// </summary>
public static class LatencySeries
{
    /// <summary>Hard cap on the number of buckets one response may contain.</summary>
    public const int MaxPoints = 240;

    /// <summary>Bucket widths the auto selection may choose from, smallest first.</summary>
    public static readonly IReadOnlyList<TimeSpan> BucketSteps =
    [
        TimeSpan.FromSeconds(1),
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(10),
        TimeSpan.FromSeconds(15),
        TimeSpan.FromSeconds(30),
        TimeSpan.FromMinutes(1),
        TimeSpan.FromMinutes(5),
        TimeSpan.FromMinutes(15),
        TimeSpan.FromMinutes(30),
        TimeSpan.FromHours(1),
    ];

    private const int PercentileDecimals = 1;

    /// <summary>
    /// The smallest standard bucket that keeps a <paramref name="window"/> inside <see cref="MaxPoints"/>; falls back
    /// to the exact minimum width when even the largest standard bucket is too fine.
    /// </summary>
    public static TimeSpan AutoBucket(TimeSpan window)
    {
        if (window <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(window), "The window must be positive.");
        }

        foreach (var step in BucketSteps)
        {
            if (EstimatePoints(window, step) <= MaxPoints)
            {
                return step;
            }
        }

        return TimeSpan.FromTicks(window.Ticks / (MaxPoints - 1) + 1);
    }

    /// <summary>
    /// Buckets <paramref name="samples"/> over [<paramref name="from"/>, <paramref name="to"/>) with the given width.
    /// Samples outside the window are ignored, and every bucket slot gets a point (count 0 and null percentiles when
    /// it held nothing) so the x-axis stays continuous.
    /// </summary>
    public static IReadOnlyList<LatencyPoint> Bucket(
        IEnumerable<LatencySample> samples,
        DateTimeOffset from,
        DateTimeOffset to,
        TimeSpan bucket)
    {
        ArgumentNullException.ThrowIfNull(samples);
        if (to <= from)
        {
            throw new ArgumentOutOfRangeException(nameof(to), "The window end must be after its start.");
        }

        if (bucket <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(bucket), "The bucket width must be positive.");
        }

        var window = to - from;
        if (EstimatePoints(window, bucket) > MaxPoints)
        {
            throw new ArgumentOutOfRangeException(
                nameof(bucket),
                $"{MaxPoints} points cannot cover a {window.TotalSeconds:0} s window with {bucket.TotalSeconds:0} s buckets.");
        }

        var bucketTicks = bucket.Ticks;
        var first = from.UtcDateTime.Ticks - Mod(from.UtcDateTime.Ticks, bucketTicks);
        var inWindow = new List<(double Ms, long Slot)>();
        foreach (var sample in samples)
        {
            var started = sample.StartedAt.ToUniversalTime().UtcDateTime.Ticks;
            if (started < from.UtcDateTime.Ticks || started >= to.UtcDateTime.Ticks)
            {
                continue;
            }

            inWindow.Add((sample.DurationMs, (started - first) / bucketTicks));
        }

        var points = new List<LatencyPoint>();
        var bySlot = inWindow.GroupBy(s => s.Slot).ToDictionary(g => g.Key, g => g.Select(s => s.Ms).ToList());
        for (var slot = 0L; first + slot * bucketTicks < to.UtcDateTime.Ticks; slot++)
        {
            if (!bySlot.TryGetValue(slot, out var values))
            {
                points.Add(new LatencyPoint(new DateTimeOffset(first + slot * bucketTicks, TimeSpan.Zero), 0, null, null));
                continue;
            }

            values.Sort();
            points.Add(new LatencyPoint(
                new DateTimeOffset(first + slot * bucketTicks, TimeSpan.Zero),
                values.Count,
                Percentile(values, 50),
                Percentile(values, 95)));
        }

        return points;
    }

    /// <summary>Nearest-rank percentile over an already sorted, non-empty list of durations.</summary>
    internal static double? Percentile(IReadOnlyList<double> sorted, int percentile)
    {
        if (sorted.Count == 0)
        {
            return null;
        }

        var rank = (int)Math.Ceiling(percentile / 100d * sorted.Count);
        return Round(sorted[Math.Clamp(rank - 1, 0, sorted.Count - 1)]);
    }

    private static double Round(double milliseconds) => Math.Round(milliseconds, PercentileDecimals, MidpointRounding.AwayFromZero);

    private static long EstimatePoints(TimeSpan window, TimeSpan bucket) =>
        (long)Math.Ceiling((double)window.Ticks / bucket.Ticks) + 1;

    private static long Mod(long value, long modulo)
    {
        var remainder = value % modulo;
        return remainder < 0 ? remainder + modulo : remainder;
    }
}
