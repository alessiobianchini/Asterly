using System.Net;
using System.Net.Http.Json;
using System.Diagnostics.Metrics;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;
using Asterly.Api.Orchestration;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;

namespace Asterly.Api.Tests;

/// <summary>Correlation ids and the extended readiness endpoint.</summary>
public sealed class ObservabilityTests : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"mafbot-obs-{Guid.NewGuid():N}");

    public ObservabilityTests() => Directory.CreateDirectory(_root);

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

    [Theory]
    [InlineData("client-corr-42", "client-corr-42")]
    [InlineData("bad id with spaces!", null)]
    [InlineData(null, null)]
    public async Task Requests_CarryACorrelationId_EchoedWhenValid(string? sent, string? expected)
    {
        await using var factory = CreateHost();
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/health");
        if (sent is not null)
        {
            request.Headers.TryAddWithoutValidation("X-Correlation-Id", sent);
        }

        var response = await client.SendAsync(request);
        var correlationId = Assert.Single(response.Headers.GetValues("X-Correlation-Id"));
        if (expected is not null)
        {
            Assert.Equal(expected, correlationId);
        }
        else
        {
            Assert.Matches("^[A-Za-z0-9._-]{8,64}$", correlationId);
            Assert.NotEqual(sent, correlationId);
        }
    }

    [Fact]
    public void ProcessStartedAt_UsesCurrentProcessStartTime()
    {
        var processStartedAt = Process.GetCurrentProcess().StartTime.ToUniversalTime();
        var observabilityStartedAt = Observability.ProcessStartedAt.UtcDateTime;

        Assert.True(
            Math.Abs((observabilityStartedAt - processStartedAt).TotalSeconds) <= 1,
            $"Observability started at {observabilityStartedAt:O}, process started at {processStartedAt:O}.");
    }

    [Fact]
    public async Task ReadyAndMetrics_UseTheInjectedStartTime()
    {
        var startedAt = new DateTimeOffset(2026, 12, 6, 8, 0, 0, TimeSpan.Zero);
        var now = new DateTimeOffset(2026, 12, 6, 8, 5, 0, TimeSpan.Zero);
        await using var factory = CreateHost(services =>
        {
            services.AddSingleton(new ApplicationStartInfo(startedAt));
            services.AddSingleton<TimeProvider>(new PinnedTimeProvider(now));
            services.AddHttpClient(Observability.HealthProbeClientName)
                .ConfigurePrimaryHttpMessageHandler(() => new StubHttpMessageHandler((_, _) =>
                    Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK))));
        });
        using var client = factory.CreateAuthenticatedClient();

        var readyResponse = await client.GetAsync("/api/health/ready");
        Assert.Equal(HttpStatusCode.OK, readyResponse.StatusCode);
        var ready = await readyResponse.Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
        Assert.Equal(300, ready.GetProperty("uptimeSeconds").GetInt64());

        var metricsResponse = await client.GetAsync("/api/observability/metrics");
        Assert.Equal(HttpStatusCode.OK, metricsResponse.StatusCode);
        var metrics = await metricsResponse.Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
        Assert.Equal(startedAt, metrics.GetProperty("startedAt").GetDateTimeOffset());
    }

    [Fact]
    public async Task Ready_ReportsDatabaseKeyringRunsVersionAndUptime()
    {
        var probeCalls = 0;
        await using var factory = CreateHost(services =>
            services.AddHttpClient("Asterly.HealthProbe")
                .ConfigurePrimaryHttpMessageHandler(() => new StubHttpMessageHandler((_, _) =>
                {
                    Interlocked.Increment(ref probeCalls);
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
                })));
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/api/health/ready");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
        Assert.Equal("ready", body.GetProperty("status").GetString());
        Assert.Equal("connected", body.GetProperty("database").GetString());
        Assert.Equal("ok", body.GetProperty("keyring").GetString());
        Assert.Equal("reachable", body.GetProperty("llmEndpoint").GetString());
        Assert.Equal(1, probeCalls);
        Assert.Equal(0, body.GetProperty("activeRuns").GetInt32());
        Assert.False(string.IsNullOrWhiteSpace(body.GetProperty("version").GetString()));
        Assert.True(body.GetProperty("uptimeSeconds").GetInt64() >= 0);
    }

    [Fact]
    public async Task Ready_Returns503WhenTheLlmEndpointCannotBeReached()
    {
        await using var factory = CreateHost(services =>
            services.AddHttpClient(Observability.HealthProbeClientName)
                .ConfigurePrimaryHttpMessageHandler(() => new StubHttpMessageHandler((_, _) =>
                    Task.FromException<HttpResponseMessage>(new HttpRequestException("connection failed")))));
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/api/health/ready");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
        Assert.Equal("unready", body.GetProperty("status").GetString());
        Assert.Equal("unreachable", body.GetProperty("llmEndpoint").GetString());
        Assert.DoesNotContain("localhost:8000", body.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RunTelemetry_PublishesApprovalAndRunFinishedToTheNotificationFeed()
    {
        var feed = new RunNotificationFeed();
        var published = new List<OrchestratorEvent>();
        feed.Published += published.Add;
        feed.Published += _ => throw new InvalidOperationException("A faulty subscriber must not break the run.");
        var writer = new RunTelemetryWriter(
            Channel.CreateUnbounded<OrchestratorEvent>().Writer,
            null,
            NullLogger.Instance,
            Guid.NewGuid(),
            feed);
        var roomId = Guid.NewGuid();

        Assert.True(writer.TryWrite(new BotMessageDeltaEvent(roomId, Guid.NewGuid(), Guid.NewGuid(), "hi", DateTimeOffset.UtcNow)));
        Assert.True(writer.TryWrite(new ApprovalRequiredEvent(roomId, Guid.NewGuid(), Guid.NewGuid(), "bot", "Deploy", "why", "impact", DateTimeOffset.UtcNow)));
        Assert.True(writer.TryWrite(new RunFinishedEvent(roomId, "Orchestrator finished", 1, DateTimeOffset.UtcNow)));

        Assert.Collection(
            published,
            e => Assert.IsType<ApprovalRequiredEvent>(e),
            e => Assert.IsType<RunFinishedEvent>(e));
    }

    [Fact]
    public void RunTelemetry_RecordsCompletedTurnsAndErrors()
    {
        using var services = new ServiceCollection().AddMetrics().BuildServiceProvider();
        var meterFactory = services.GetRequiredService<IMeterFactory>();
        using var capture = new MetricCapture(meterFactory);

        var metrics = new AsterlyMetrics(meterFactory);
        metrics.ApprovalRequestsPerRun(0, "turbo");
        var writer = new RunTelemetryWriter(
            Channel.CreateUnbounded<OrchestratorEvent>().Writer,
            metrics,
            NullLogger.Instance,
            Guid.NewGuid());

        writer.TryWrite(new BotMessageEndEvent(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "bot", "reply", null, null, DateTimeOffset.UtcNow));
        writer.TryWrite(new RunErrorEvent(Guid.NewGuid(), "failed", DateTimeOffset.UtcNow));

        Assert.Equal(1, capture.Count("asterly.turns.completed"));
        Assert.Equal(1, capture.Count("asterly.errors"));
        Assert.Contains(capture.Measurements, m => m.Name == "asterly.run.approval_requests" && m.Value == 0 && Equals(m.Tags.GetValueOrDefault("mode"), "turbo"));
    }

    [Fact]
    public async Task Ready_Returns503WhenTheKeyringCannotDecrypt()
    {
        await using var factory = CreateHost(services =>
        {
            services.RemoveAll<IDataProtectionProvider>();
            services.AddSingleton<IDataProtectionProvider>(new KeyringLostProvider());
        });
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/api/health/ready");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
        Assert.Equal("unready", body.GetProperty("status").GetString());
        Assert.Equal("unavailable", body.GetProperty("keyring").GetString());
    }

    private WebApplicationFactory<Program> CreateHost(Action<IServiceCollection>? configureServices = null) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("ConnectionStrings:DefaultConnection", $"Data Source={Path.Combine(_root, "mafbot.db")}");
            builder.UseSetting("DataProtection:KeysPath", Path.Combine(_root, "keys"));
            if (configureServices is not null)
            {
                builder.ConfigureServices(configureServices);
            }
        });

    private sealed class StubHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) => send(request, cancellationToken);
    }

    private sealed class PinnedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    /// <summary>Encrypts, but can no longer decrypt (keys lost after the data was written).</summary>
    private sealed class KeyringLostProvider : IDataProtectionProvider, IDataProtector
    {
        public IDataProtector CreateProtector(string purpose) => this;

        public byte[] Protect(byte[] plaintext) => [.. plaintext.Reverse()];

        public byte[] Unprotect(byte[] protectedData) => throw new CryptographicException("The key was not found in the key ring.");
    }
}
