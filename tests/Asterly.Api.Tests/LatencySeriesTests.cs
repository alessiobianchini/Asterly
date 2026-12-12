using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Asterly.Api.Tests;

/// <summary>
/// Issue #191: the Settings → Observability latency panel needs a server-side time series. These tests pin the
/// bucketing and percentile rules (pure, no transport) and the shape of GET /api/observability/series.
/// </summary>
public class LatencySeriesTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 15, 10, 0, 0, TimeSpan.Zero);

    private static LatencySample Sample(double offsetMs, double durationMs) =>
        new(T0.AddMilliseconds(offsetMs), durationMs);

    [Fact]
    public void Bucket_EmptyWindow_EmitsOneZeroBucketPerSlot()
    {
        var points = LatencySeries.Bucket([], T0, T0.AddMinutes(5), TimeSpan.FromMinutes(1));

        Assert.Equal(5, points.Count);
        Assert.Equal(T0, points[0].BucketStart);
        Assert.All(points, p =>
        {
            Assert.Equal(0, p.Count);
            Assert.Null(p.P50);
            Assert.Null(p.P95);
        });
    }

    [Fact]
    public void Bucket_UsesTheNearestRankOnTheSortedSamples()
    {
        // 100 samples of 1..100 ms inside one bucket: p50 is the 50th value, p95 the 95th.
        var samples = Enumerable.Range(0, 100).Select(i => Sample(i, i + 1)).ToList();

        var point = Assert.Single(LatencySeries.Bucket(samples, T0, T0.AddSeconds(1), TimeSpan.FromMinutes(1)));

        Assert.Equal(100, point.Count);
        Assert.Equal(50d, point.P50!.Value);
        Assert.Equal(95d, point.P95!.Value);
    }

    [Fact]
    public void Bucket_SingleSample_ReportsItForEveryPercentile()
    {
        var point = Assert.Single(LatencySeries.Bucket([Sample(0, 42.7)], T0, T0.AddMinutes(1), TimeSpan.FromMinutes(1)));

        Assert.Equal(42.7d, point.P50!.Value, 1);
        Assert.Equal(42.7d, point.P95!.Value, 1);
    }

    [Fact]
    public void Bucket_Ties_AreStable()
    {
        var samples = Enumerable.Range(0, 9).Select(i => Sample(i, 7)).ToList();

        var point = Assert.Single(LatencySeries.Bucket(samples, T0, T0.AddMinutes(1), TimeSpan.FromMinutes(1)));

        Assert.Equal(7d, point.P50!.Value);
        Assert.Equal(7d, point.P95!.Value);
    }

    [Fact]
    public void Bucket_FewerSamplesThanTheRank_ClampsToTheLastSample()
    {
        var samples = new[] { Sample(0, 10), Sample(1, 20), Sample(2, 30) };

        var point = Assert.Single(LatencySeries.Bucket(samples, T0, T0.AddMinutes(1), TimeSpan.FromMinutes(1)));

        Assert.Equal(20d, point.P50!.Value);
        Assert.Equal(30d, point.P95!.Value);
    }

    [Fact]
    public void Bucket_IsLeftClosedRightOpenAndAlignedToTheEpoch()
    {
        var samples = new[]
        {
            Sample(-1, 5),   // before the window
            Sample(5, 10),   // == since, kept
            Sample(100, 20), // exactly on a bucket edge, goes to the second bucket
            Sample(304, 30), // last bucket
            Sample(305, 40), // == until, excluded
        };

        var points = LatencySeries.Bucket(samples, T0.AddMilliseconds(5), T0.AddMilliseconds(305), TimeSpan.FromMilliseconds(100));

        // Continuous axis: the aligned bucket that only partly overlaps the window is kept, empty buckets too.
        Assert.Equal([1, 1, 0, 1], points.Select(p => p.Count));
        Assert.Equal([0d, 100d, 200d, 300d], points.Select(p => (p.BucketStart - T0).TotalMilliseconds));
        Assert.Equal(20d, points[1].P50!.Value);
        Assert.Null(points[2].P50);
    }

    [Fact]
    public void Bucket_IgnoresSamplesBeforeSinceInsideTheFirstAlignedBucket()
    {
        // The window starts 5 ms into an aligned bucket: a sample at +1 ms must not be counted.
        var points = LatencySeries.Bucket([Sample(1, 9)], T0.AddMilliseconds(5), T0.AddMinutes(1), TimeSpan.FromMinutes(1));

        Assert.Equal(0, points.Sum(p => p.Count));
    }

    [Fact]
    public void Bucket_DoesNotDependOnTheSampleOrder()
    {
        var ordered = Enumerable.Range(0, 30).Select(i => Sample(i, i / 3d)).ToList();
        // 7 and 30 are coprime, so this is a deterministic order different from the original.
        var shuffled = ordered
            .Select((sample, i) => (sample, Key: (i * 7) % 30))
            .OrderBy(pair => pair.Key)
            .Select(pair => pair.sample)
            .ToList();

        var a = Assert.Single(LatencySeries.Bucket(ordered, T0, T0.AddMinutes(1), TimeSpan.FromMinutes(1)));
        var b = Assert.Single(LatencySeries.Bucket(shuffled, T0, T0.AddMinutes(1), TimeSpan.FromMinutes(1)));

        Assert.Equal(a.P50, b.P50);
        Assert.Equal(a.P95, b.P95);
    }

    [Fact]
    public void Bucket_RoundsToTenthsOfAMillisecondDeterministically()
    {
        var samples = new[] { Sample(0, 1.0 / 3), Sample(1, 2.0 / 3), Sample(2, 1.0 / 3) };

        var point = Assert.Single(LatencySeries.Bucket(samples, T0, T0.AddMinutes(1), TimeSpan.FromMinutes(1)));

        Assert.Equal(0.3d, point.P50!.Value, 1);
        Assert.Equal(Math.Round(2d / 3, 1, MidpointRounding.AwayFromZero), point.P95!.Value);
    }

    [Fact]
    public void Bucket_RejectsAWindowThatNeedsMorePointsThanTheCap()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            LatencySeries.Bucket([], T0, T0.AddHours(1), TimeSpan.FromMilliseconds(1)));
    }

    [Theory]
    [InlineData(5)]
    [InlineData(15)]
    [InlineData(60)]
    [InlineData(360)]
    [InlineData(1440)]
    [InlineData(43200)]
    public void AutoBucket_KeepsTheSeriesWithinThePointCap(int spanMinutes)
    {
        var span = TimeSpan.FromMinutes(spanMinutes);

        var bucket = LatencySeries.AutoBucket(span);
        var points = LatencySeries.Bucket([], T0, T0 + span, bucket);

        Assert.True(bucket > TimeSpan.Zero);
        Assert.True(points.Count <= LatencySeries.MaxPoints, $"{spanMinutes} min produced {points.Count} points.");
    }

    [Fact]
    public void AutoBucket_ChoosesAFiveSecondBucketForAFifteenMinuteWindow()
    {
        Assert.Equal(TimeSpan.FromSeconds(5), LatencySeries.AutoBucket(TimeSpan.FromMinutes(15)));
    }

    [Fact]
    public void AutoBucket_RejectsANonPositiveWindow() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => LatencySeries.AutoBucket(TimeSpan.Zero));
}

public class LatencySeriesEndpointTests : IAsyncDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"mafbot-series-{Guid.NewGuid():N}");
    private readonly WebApplicationFactory<Program> _factory;

    public LatencySeriesEndpointTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "logs"));
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("ConnectionStrings:DefaultConnection", $"Data Source={Path.Combine(_root, "mafbot.db")}");
            builder.UseSetting("Support:LogsDirectory", Path.Combine(_root, "logs"));
        });
    }

    private async Task<JsonElement> GetAsync(string url)
    {
        using var client = _factory.CreateAuthenticatedClient();
        using var response = await client.GetAsync(url);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(
            response.StatusCode == HttpStatusCode.OK,
            $"GET {url} returned {(int)response.StatusCode}: {body}");
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    [Fact]
    public async Task Series_ReturnsBucketsForTheRequestsInTheWindow()
    {
        using (var client = _factory.CreateAuthenticatedClient())
        {
            using var _ = await client.GetAsync("/api/audit");
        }

        var until = DateTimeOffset.UtcNow;
        var result = await GetAsync(
            $"/api/observability/series?since={Uri.EscapeDataString(until.AddMinutes(-15).ToString("O"))}"
            + $"&until={Uri.EscapeDataString(until.ToString("O"))}");

        var total = 0;
        foreach (var point in result.GetProperty("points").EnumerateArray())
        {
            total += point.GetProperty("count").GetInt32();
            if (point.GetProperty("count").GetInt32() > 0)
            {
                Assert.True(point.GetProperty("p50").GetDouble() >= 0);
                Assert.True(point.GetProperty("p95").GetDouble() >= point.GetProperty("p50").GetDouble());
            }
        }

        Assert.True(total > 0, "the window held no requests even though /api/audit was called");
        Assert.InRange(result.GetProperty("bucketMs").GetDouble(), 1_000, double.MaxValue);
        Assert.True(result.GetProperty("from").GetDateTime() < result.GetProperty("to").GetDateTime());
    }

    [Fact]
    public async Task Series_WithoutTrafficInTheWindow_ReportsNoData()
    {
        var result = await GetAsync(
            "/api/observability/series?since=2000-01-01T00:00:00Z&until=2000-01-02T00:00:00Z");

        Assert.All(result.GetProperty("points").EnumerateArray(), point =>
            Assert.Equal(0, point.GetProperty("count").GetInt32()));
        Assert.True(result.GetProperty("partial").GetBoolean());
    }

    [Fact]
    public async Task Series_WithAnUnparsableSince_IsABadRequest()
    {
        using var client = _factory.CreateAuthenticatedClient();

        using var response = await client.GetAsync("/api/observability/series?since=last-tuesday");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Series_WithUntilNotAfterSince_IsABadRequest()
    {
        using var client = _factory.CreateAuthenticatedClient();

        using var response = await client.GetAsync(
            "/api/observability/series?since=2026-01-15T10:00:00Z&until=2026-01-15T10:00:00Z");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    public async ValueTask DisposeAsync()
    {
        await _factory.DisposeAsync();
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }
}
