using System.Globalization;
using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace Asterly.Api.Tests;

/// <summary>
/// Issue 678, first checkbox. /api/health/ready (Observability.MapReadinessEndpoint) runs a DB
/// connect check plus an outbound HEAD probe to the configured LLM endpoint on every call, and
/// AccessControl.IsProtectedApi excludes /api/health from the global limiter, so the issue observed
/// 25 consecutive calls with no 429. Acceptance from the issue: cache the probe for a few seconds,
/// and limit /api/health/ready per client.
/// Red until both halves exist. Everything is asserted through observable behaviour - probe transport
/// call counts and status codes - never a cache class or private field, so any correct implementation
/// (in-memory TTL verdict, response cache, or a dedicated limiter) can turn these green.
/// </summary>
public sealed class ReadinessProbeCacheTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"asterly-678-{Guid.NewGuid():N}");

    public ReadinessProbeCacheTests() => Directory.CreateDirectory(_root);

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

    private string DbPath => Path.Combine(_root, "asterly.db");
    private string KeysPath => Path.Combine(_root, "keys");

    private WebApplicationFactory<Program> CreateHost(
        CountingProbeHandler handler,
        IDictionary<string, string?>? settings = null,
        Action<IServiceCollection>? configureServices = null) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            if (configureServices is not null)
            {
                // Deferred, so it runs after the app's own registrations and can replace TimeProvider.System.
                builder.ConfigureServices(configureServices);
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

            // Replace only the transport behind the named health-probe client (the seam
            // HealthEndpointTests already uses), so probes are counted without any real network call.
            builder.ConfigureServices(services => services
                .AddHttpClient(Observability.HealthProbeClientName)
                .ConfigurePrimaryHttpMessageHandler(() => handler));
        });

    [Fact]
    public async Task RepeatedReadinessCalls_ProbeTheLlmEndpointOnlyOnceWhileTheVerdictIsFresh()
    {
        var handler = new CountingProbeHandler();
        using var factory = CreateHost(handler);
        using var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/health/ready")).StatusCode);
        var probesAfterFirst = handler.ProbeCount;
        Assert.True(probesAfterFirst >= 1, "the first readiness call must actually probe the endpoint");

        // AC: the result is cached for a few seconds, so immediate repeats must not re-probe.
        // Red today: every request runs the DB check and the outbound HEAD again.
        for (var i = 0; i < 5; i++)
        {
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/health/ready")).StatusCode);
        }

        Assert.Equal(probesAfterFirst, handler.ProbeCount);
    }

    [Fact]
    public async Task AnExpiredVerdict_IsProbedAgain_SoAnOutageIsNotHiddenForever()
    {
        // The other half of "cache for a few seconds": the four tests above all use the system clock, so
        // a cache that never expired would pass them. A pinned clock makes the TTL observable: the verdict
        // is reused inside it and re-probed past it, otherwise a cached "ready" could mask an outage.
        var handler = new CountingProbeHandler();
        var time = new ManualTimeProvider();
        using var factory = CreateHost(handler, configureServices: services =>
        {
            services.AddSingleton<TimeProvider>(time);
        });
        using var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/health/ready")).StatusCode);
        var probesAfterFirst = handler.ProbeCount;
        Assert.True(probesAfterFirst >= 1);

        // Still inside the TTL window: no new probe.
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/health/ready")).StatusCode);
        Assert.Equal(probesAfterFirst, handler.ProbeCount);

        // Past the TTL: the verdict must be recomputed, not served forever.
        time.Advance(ReadinessProbeCache.Ttl + TimeSpan.FromSeconds(1));
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/health/ready")).StatusCode);
        Assert.True(handler.ProbeCount > probesAfterFirst,
            $"advancing past the {ReadinessProbeCache.Ttl} TTL must re-probe, but the count stayed at {handler.ProbeCount}.");
    }

    [Fact]
    public async Task ReadinessCalls_AreLimitedPerClient_ButStayUnauthenticated()
    {
        var handler = new CountingProbeHandler();
        // Both plausible budgets are pinned small: the fix may cover readiness through the existing
        // api partition or through a dedicated health budget, and either satisfies the acceptance.
        using var factory = CreateHost(handler, new Dictionary<string, string?>
        {
            ["RateLimiting:ApiPermitsPerMinute"] = "4",
            ["RateLimiting:HealthPermitsPerMinute"] = "4"
        });
        using var client = factory.CreateClient();

        var responses = new List<HttpResponseMessage>();
        for (var i = 0; i < 12; i++)
        {
            responses.Add(await client.GetAsync("/api/health/ready"));
        }

        try
        {
            // AC: readiness is rate-limited per client. Red today: it is excluded from the limiter,
            // so all 12 calls return 200 (the issue observed 25/25).
            Assert.Contains(responses, r => r.StatusCode == HttpStatusCode.TooManyRequests);

            // And limiting must not turn the probe into a credentialed endpoint: a monitoring agent
            // with no token must still get a verdict, never a 401.
            Assert.DoesNotContain(responses, r => r.StatusCode == HttpStatusCode.Unauthorized);
            Assert.All(responses, r => Assert.Contains(r.StatusCode,
                new[] { HttpStatusCode.OK, HttpStatusCode.TooManyRequests }));

            var rejected = responses.First(r => r.StatusCode == HttpStatusCode.TooManyRequests);
            var retryAfter = Assert.Single(rejected.Headers.GetValues("Retry-After"));
            Assert.True(int.TryParse(retryAfter, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds) && seconds >= 1,
                $"Retry-After must be a positive number of seconds, got '{retryAfter}'.");
        }
        finally
        {
            foreach (var response in responses)
            {
                response.Dispose();
            }
        }
    }

    [Fact]
    public async Task AFailedProbeReportsUnready_AndIsStillServedFromCacheWhileFresh()
    {
        // A transport failure is what makes readiness answer 503. A failing endpoint is polled at the
        // same rate, so the cached-verdict guarantee has to hold for the unready path too.
        var handler = new CountingProbeHandler(unreachable: true);
        using var factory = CreateHost(handler);
        using var client = factory.CreateClient();

        var first = await client.GetAsync("/api/health/ready");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, first.StatusCode);
        var probesAfterFirst = handler.ProbeCount;

        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("/api/health/ready")).StatusCode);
        }

        Assert.Equal(probesAfterFirst, handler.ProbeCount);
    }

    [Fact]
    public async Task ThePlainLivenessEndpoint_KeepsItsFastUnlimitedPath()
    {
        // Regression guard for the other half of the decision: /api/health runs no probe at all, and
        // throttling it would make a supervisor restart loop look like a healthy-but-refusing host.
        var handler = new CountingProbeHandler();
        using var factory = CreateHost(handler, new Dictionary<string, string?>
        {
            ["RateLimiting:ApiPermitsPerMinute"] = "2",
            ["RateLimiting:HealthPermitsPerMinute"] = "2"
        });
        using var client = factory.CreateClient();

        for (var i = 0; i < 6; i++)
        {
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/health")).StatusCode);
        }

        Assert.Equal(0, handler.ProbeCount);
    }

    private sealed class CountingProbeHandler(bool unreachable = false) : HttpMessageHandler
    {
        private int _count;

        public int ProbeCount => Volatile.Read(ref _count);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _count);
            // ProbeLlmEndpointAsync treats any HTTP answer as "reachable", so an unready verdict has to
            // be produced by a transport failure rather than by an error status code.
            return unreachable
                ? Task.FromException<HttpResponseMessage>(new HttpRequestException("stubbed unreachable endpoint"))
                : Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }
}
