using System.Diagnostics;
using System.Net;
using System.Runtime.CompilerServices;
using Asterly.Api.Data;
using Asterly.Api.Orchestration;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Asterly.Api.Tests;

public partial class GroupChatOrchestratorTests
{
    private static IConfiguration ResilienceConfig(
        int maxAttempts = 3,
        int baseDelayMs = 1,
        double responseTimeoutSeconds = 10,
        double maxRetryDelaySeconds = 30,
        double streamIdleTimeoutSeconds = 90) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Resilience:MaxAttempts"] = maxAttempts.ToString(),
                ["Resilience:BaseDelayMilliseconds"] = baseDelayMs.ToString(),
                ["Resilience:ResponseTimeoutSeconds"] = responseTimeoutSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["Resilience:MaxRetryDelaySeconds"] = maxRetryDelaySeconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["Resilience:StreamIdleTimeoutSeconds"] = streamIdleTimeoutSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture)
            })
            .Build();

    private static Exception TransientError(string kind) => kind switch
    {
        "503" => new HttpRequestException("Provider request failed with HTTP 503: overloaded", null, HttpStatusCode.ServiceUnavailable),
        "429" => new HttpRequestException("Provider request failed with HTTP 429: slow down", null, HttpStatusCode.TooManyRequests),
        "network" => new HttpRequestException(HttpRequestError.ConnectionError, "No connection could be made"),
        "timeout" => new TimeoutException("The operation timed out."),
        "http-client-timeout" => new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout.", new TimeoutException()),
        "400" => new HttpRequestException("Provider request failed with HTTP 400: bad request", null, HttpStatusCode.BadRequest),
        "401" => new HttpRequestException("Provider request failed with HTTP 401: invalid key sk-abcdefghijklmnopqrstu", null, HttpStatusCode.Unauthorized),
        _ => new InvalidOperationException("Unexpected provider bug")
    };

    private static async Task<(List<OrchestratorEvent> Events, ChatRoom Room)> RunFlakyAsync(
        FlakyChatClient client,
        IConfiguration config,
        IEnumerable<Asterly.Api.Plugins.IBotPluginProvider>? pluginProviders = null,
        Action<AsterlyDbContext, ChatRoom>? setup = null,
        Action<IServiceCollection>? configureServices = null,
        int maxTurns = 1,
        LlmOutageRegistry? outageRegistry = null,
        string senderName = "User",
        Action<AsterlyDbContext>? afterRun = null)
    {
        var (db, conn) = await CreateSqliteDbAsync();
        await using var _ = conn;
        await using var __ = db;
        var endpoint = CreateDefaultEndpoint();
        var bot = CreateBot("BotA", endpoint);
        var room = await SeedRoomAsync(db, endpoint, maxTurns, bot);
        setup?.Invoke(db, room);
        await db.SaveChangesAsync();

        var orchestrator = CreateOrchestrator(db, client, pluginProviders: pluginProviders, configuration: config, configureServices: configureServices, outageRegistry: outageRegistry);
        var events = new List<OrchestratorEvent>();
        await foreach (var ev in orchestrator.RunRoomTurnAsync(room.Id, "@BotA go", senderName: senderName))
        {
            events.Add(ev);
        }

        afterRun?.Invoke(db);
        return (events, room);
    }

    [Theory]
    [InlineData("503")]
    [InlineData("429")]
    [InlineData("network")]
    [InlineData("timeout")]
    [InlineData("http-client-timeout")]
    public async Task RunRoomTurnAsync_TransientLlmError_BeforeFirstToken_IsRetried(string kind)
    {
        var client = new FlakyChatClient(FlakyChatClient.Fail(TransientError(kind)), FlakyChatClient.Text("Recovered."));

        var (events, _) = await RunFlakyAsync(client, ResilienceConfig());

        Assert.Equal(2, client.StreamingCalls);
        Assert.Empty(events.OfType<RunErrorEvent>());
        Assert.Equal("Recovered.", Assert.Single(events.OfType<BotMessageEndEvent>()).Content);
        var retry = Assert.Single(events.OfType<OrchestratorStatusEvent>(), e => e.Status == "retrying");
        Assert.Contains("attempt 2 of 3", retry.Detail);
    }

    [Theory]
    [InlineData("400", "HTTP 400")]
    [InlineData("401", "HTTP 401")]
    [InlineData("bug", "Unexpected provider bug")]
    public async Task RunRoomTurnAsync_NonTransientLlmError_IsNotRetried(string kind, string expectedInMessage)
    {
        var client = new FlakyChatClient(FlakyChatClient.Fail(TransientError(kind)), FlakyChatClient.Text("never"));

        var (events, _) = await RunFlakyAsync(client, ResilienceConfig());

        Assert.Equal(1, client.StreamingCalls);
        var error = Assert.Single(events.OfType<RunErrorEvent>()).Error;
        Assert.Contains(expectedInMessage, error);
        Assert.DoesNotContain("sk-abcdefghijklmnopqrstu", error);
        Assert.DoesNotContain("   at ", error);
        Assert.DoesNotContain(events.OfType<OrchestratorStatusEvent>(), e => e.Status == "retrying");
    }

    [Fact]
    public async Task RunRoomTurnAsync_PersistentTransientError_StopsAfterMaxAttemptsWithClearMessage()
    {
        var client = new FlakyChatClient(Enumerable.Repeat(FlakyChatClient.Fail(TransientError("503")), 5).ToArray());

        var (events, _) = await RunFlakyAsync(client, ResilienceConfig(maxAttempts: 3));

        Assert.Equal(3, client.StreamingCalls);
        var error = Assert.Single(events.OfType<RunErrorEvent>()).Error;
        Assert.Contains("default-llm", error);
        Assert.Contains("HTTP 503", error);
        Assert.Contains("3 attempts", error);
        Assert.Equal(2, events.OfType<OrchestratorStatusEvent>().Count(e => e.Status == "retrying"));
    }

    [Fact]
    public async Task RunRoomTurnAsync_RetryAfter_IsHonoredInsteadOfBackoff()
    {
        var rateLimited = TransientError("429");
        rateLimited.Data[LlmResilience.RetryAfterDataKey] = TimeSpan.FromSeconds(1);
        var client = new FlakyChatClient(FlakyChatClient.Fail(rateLimited), FlakyChatClient.Text("ok"));

        var stopwatch = Stopwatch.StartNew();
        var (events, _) = await RunFlakyAsync(client, ResilienceConfig(baseDelayMs: 1));
        stopwatch.Stop();

        Assert.Equal(2, client.StreamingCalls);
        Assert.True(stopwatch.Elapsed >= TimeSpan.FromMilliseconds(900), $"waited only {stopwatch.Elapsed}");
        Assert.Contains("retrying in 1 s", Assert.Single(events.OfType<OrchestratorStatusEvent>(), e => e.Status == "retrying").Detail);
    }

    [Fact]
    public async Task RunRoomTurnAsync_RetryAfterAboveMaximumDelay_FailsWithoutWaiting()
    {
        var rateLimited = TransientError("429");
        rateLimited.Data[LlmResilience.RetryAfterDataKey] = TimeSpan.FromSeconds(120);
        var client = new FlakyChatClient(FlakyChatClient.Fail(rateLimited), FlakyChatClient.Text("ok"));

        var (events, _) = await RunFlakyAsync(client, ResilienceConfig(maxRetryDelaySeconds: 30));

        Assert.Equal(1, client.StreamingCalls);
        var error = Assert.Single(events.OfType<RunErrorEvent>()).Error;
        Assert.Contains("HTTP 429", error);
        Assert.Contains("120 s", error);
    }

    [Fact]
    public async Task RunRoomTurnAsync_ErrorAfterFirstToken_IsNotRetried()
    {
        var client = new FlakyChatClient(FlakyChatClient.TextThenFail("Partial answer", TransientError("503")), FlakyChatClient.Text("never"));

        var (events, _) = await RunFlakyAsync(client, ResilienceConfig());

        Assert.Equal(1, client.StreamingCalls);
        Assert.Single(events.OfType<RunErrorEvent>());
        Assert.DoesNotContain(events.OfType<OrchestratorStatusEvent>(), e => e.Status == "retrying");
    }

    [Fact]
    public async Task RunRoomTurnAsync_ErrorAfterWriteToolCall_DoesNotRetryOrRepeatTheTool()
    {
        var provider = new CountingWriteToolProvider();
        var client = new FlakyChatClient(
            FlakyChatClient.ToolCall("call-1", CountingWriteToolProvider.ToolName),
            FlakyChatClient.Fail(TransientError("503")),
            FlakyChatClient.Text("never"));

        var (events, _) = await RunFlakyAsync(client, ResilienceConfig(), [provider], (db, room) =>
        {
            db.PluginRegistryEntries.Add(new PluginRegistryEntry
            {
                Id = Guid.NewGuid(),
                Name = "writer",
                Kind = CountingWriteToolProvider.PluginKind,
                IsEnabled = true,
                ConfigJson = "{}"
            });
            room.PluginBindingsJson = """["writer"]""";
        });

        Assert.Equal(1, provider.Invocations);
        Assert.Equal(2, client.StreamingCalls);
        Assert.Single(events.OfType<RunErrorEvent>());
        Assert.DoesNotContain(events.OfType<OrchestratorStatusEvent>(), e => e.Status == "retrying");
    }

    [Fact]
    public async Task RunRoomTurnAsync_NoFirstResponseWithinTimeout_IsRetriedAndCounted()
    {
        using var meterServices = new ServiceCollection().AddMetrics().BuildServiceProvider();
        var meterFactory = meterServices.GetRequiredService<System.Diagnostics.Metrics.IMeterFactory>();
        using var metrics = new MetricCapture(meterFactory);
        var client = new FlakyChatClient(FlakyChatClient.Hang(), FlakyChatClient.Text("ok"));

        var (events, _) = await RunFlakyAsync(
            client,
            ResilienceConfig(responseTimeoutSeconds: 0.3),
            configureServices: services => services.AddSingleton(new AsterlyMetrics(meterFactory)));

        Assert.Equal(2, client.StreamingCalls);
        Assert.Empty(events.OfType<RunErrorEvent>());
        Assert.Equal(2, metrics.Sum("asterly.llm.attempts"));
        Assert.Equal(1, metrics.Sum("asterly.llm.retries", "reason", "timeout"));
        Assert.Equal(1, metrics.Sum("asterly.llm.timeouts"));
    }

    [Fact]
    public async Task RunRoomTurnAsync_StopDuringBackoff_CancelsImmediately()
    {
        var (db, conn) = await CreateSqliteDbAsync();
        await using var _ = conn;
        await using var __ = db;
        var endpoint = CreateDefaultEndpoint();
        var room = await SeedRoomAsync(db, endpoint, 1, CreateBot("BotA", endpoint));
        var client = new FlakyChatClient(FlakyChatClient.Fail(TransientError("503")), FlakyChatClient.Text("never"));
        var orchestrator = CreateOrchestrator(db, client, configuration: ResilienceConfig(baseDelayMs: 30_000));

        var events = new List<OrchestratorEvent>();
        var stopwatch = Stopwatch.StartNew();
        await foreach (var ev in orchestrator.RunRoomTurnAsync(room.Id, "@BotA go"))
        {
            events.Add(ev);
            if (ev is OrchestratorStatusEvent { Status: "retrying" })
            {
                Assert.True(orchestrator.CancelRoomRun(room.Id));
            }
        }

        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5), $"took {stopwatch.Elapsed}");
        Assert.Equal(1, client.StreamingCalls);
        Assert.Equal("Cancelled", Assert.Single(events.OfType<RunFinishedEvent>()).Reason);
    }

    [Fact]
    public async Task RunRoomTurnAsync_WhileRoomIsBusy_ReportsBusyUnlessReplaceIsRequested()
    {
        var (db, conn) = await CreateSqliteDbAsync();
        await using var _ = conn;
        await using var __ = db;
        var endpoint = CreateDefaultEndpoint();
        var room = await SeedRoomAsync(db, endpoint, 1, CreateBot("BotA", endpoint));
        var registry = new InMemoryRunRegistry();
        var client = new FlakyChatClient(FlakyChatClient.Hang(), FlakyChatClient.Text("Replacement done."));
        var orchestrator = CreateOrchestrator(db, client, registry, configuration: ResilienceConfig(responseTimeoutSeconds: 60));

        var first = orchestrator.RunRoomTurnAsync(room.Id, "@BotA long task").GetAsyncEnumerator();
        while (await first.MoveNextAsync() && first.Current is not BotMessageStartEvent)
        {
        }

        var busy = new List<OrchestratorEvent>();
        await foreach (var ev in orchestrator.RunRoomTurnAsync(room.Id, "@BotA second tab"))
        {
            busy.Add(ev);
        }

        Assert.IsType<RoomBusyEvent>(Assert.Single(busy));
        Assert.True(registry.IsRunActive(room.Id), "the running run must not be cancelled");

        var replaced = new List<OrchestratorEvent>();
        await foreach (var ev in orchestrator.RunRoomTurnAsync(room.Id, "@BotA replace it", replaceActiveRun: true))
        {
            replaced.Add(ev);
        }

        Assert.Equal("Replacement done.", Assert.Single(replaced.OfType<BotMessageEndEvent>()).Content);
        var firstEvents = new List<OrchestratorEvent>();
        while (await first.MoveNextAsync())
        {
            firstEvents.Add(first.Current);
        }

        await first.DisposeAsync();
        Assert.Equal("Cancelled", Assert.Single(firstEvents.OfType<RunFinishedEvent>()).Reason);
    }

    [Fact]
    public async Task RunRoomTurnAsync_SpeakerSelectorTransientError_IsRetried()
    {
        var client = new FlakyChatClient();
        client.ResponseSteps.Enqueue(FlakyChatClient.Throw(TransientError("503")));
        client.ResponseSteps.Enqueue(FlakyChatClient.Reply("BotA"));

        var events = await RunTwoBotsWithoutMentionAsync(client);

        Assert.Empty(events.OfType<RunErrorEvent>());
        Assert.Equal(3, client.ResponseCalls); // 503, "BotA", then DONE after BotA's turn
        Assert.Contains("HTTP 503", Assert.Single(events.OfType<OrchestratorStatusEvent>(), e => e.Status == "retrying").Detail);
        Assert.Equal("BotA", Assert.Single(events.OfType<BotMessageEndEvent>()).BotName);
    }

    [Fact]
    public async Task RunRoomTurnAsync_SpeakerSelectorPermanentError_IsNotRetried()
    {
        var client = new FlakyChatClient();
        client.ResponseSteps.Enqueue(FlakyChatClient.Throw(TransientError("400")));

        var events = await RunTwoBotsWithoutMentionAsync(client);

        Assert.Equal(1, client.ResponseCalls);
        Assert.Contains("HTTP 400", Assert.Single(events.OfType<RunErrorEvent>()).Error);
    }

    private static async Task<List<OrchestratorEvent>> RunTwoBotsWithoutMentionAsync(FlakyChatClient client)
    {
        var (db, conn) = await CreateSqliteDbAsync();
        await using var _ = conn;
        await using var __ = db;
        var endpoint = CreateDefaultEndpoint();
        var room = await SeedRoomAsync(db, endpoint, 6, CreateBot("BotA", endpoint), CreateBot("BotB", endpoint));
        var orchestrator = CreateOrchestrator(db, client, configuration: ResilienceConfig());

        var events = new List<OrchestratorEvent>();
        await foreach (var ev in orchestrator.RunRoomTurnAsync(room.Id, "Hello team"))
        {
            events.Add(ev);
        }

        return events;
    }

    [Fact]
    public async Task TryCompactAsync_TransientError_IsRetried()
    {
        var (db, conn) = await CreateSqliteDbAsync();
        await using var _ = conn;
        await using var __ = db;
        var endpoint = CreateDefaultEndpoint();
        var room = await SeedRoomAsync(db, endpoint, 6, CreateBot("BotA", endpoint));
        var slice = Enumerable.Range(1, 3).Select(i => new Asterly.Api.Data.ChatMessage
        {
            Id = Guid.NewGuid(),
            ChatRoomId = room.Id,
            Role = "user",
            SenderName = "User",
            Content = $"Message {i}",
            CreatedAt = DateTimeOffset.UtcNow.AddMinutes(i)
        }).ToList();
        var client = new FlakyChatClient();
        client.ResponseSteps.Enqueue(FlakyChatClient.Throw(TransientError("429")));
        client.ResponseSteps.Enqueue(FlakyChatClient.Reply("## Current goal\nShip the release"));
        var retries = new List<string>();
        var policy = new LlmCallPolicy(
            ResilienceOptions.Read(ResilienceConfig()),
            null,
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance,
            (detail, _) =>
            {
                retries.Add(detail);
                return ValueTask.CompletedTask;
            });

        var compacted = await RoomMemoryCompactor.TryCompactAsync(
            db, room, slice, client, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, CancellationToken.None, llmPolicy: policy);

        Assert.True(compacted);
        Assert.Equal(2, client.ResponseCalls);
        Assert.Contains("Ship the release", room.MemorySummary);
        Assert.Contains("HTTP 429", Assert.Single(retries));
    }

    [Fact]
    public async Task RunRoomTurnAsync_StreamIdleAfterFirstToken_StopsTheTurnWithoutRetry()
    {
        using var meterServices = new ServiceCollection().AddMetrics().BuildServiceProvider();
        var meterFactory = meterServices.GetRequiredService<System.Diagnostics.Metrics.IMeterFactory>();
        using var metrics = new MetricCapture(meterFactory);
        var client = new FlakyChatClient(FlakyChatClient.TextThenHang("Partial"), FlakyChatClient.Text("never"));

        // Guarded: without the idle timeout this run would hang forever instead of failing.
        var (events, _) = await RunFlakyAsync(
            client,
            ResilienceConfig(streamIdleTimeoutSeconds: 0.3),
            configureServices: services => services.AddSingleton(new AsterlyMetrics(meterFactory))).WaitAsync(TimeSpan.FromSeconds(15));

        Assert.Equal(1, client.StreamingCalls);
        Assert.Contains("stopped sending data", Assert.Single(events.OfType<RunErrorEvent>()).Error);
        Assert.DoesNotContain(events.OfType<OrchestratorStatusEvent>(), e => e.Status == "retrying");
        Assert.Equal(1, metrics.Sum("asterly.llm.timeouts"));
    }

    [Fact]
    public async Task RunRoomTurnAsync_ToolRunningLongerThanIdleTimeout_IsNotCutOff()
    {
        var provider = new CountingWriteToolProvider(TimeSpan.FromMilliseconds(900));
        var client = new FlakyChatClient(
            FlakyChatClient.ToolCall("call-1", CountingWriteToolProvider.ToolName),
            FlakyChatClient.Text("Issue created."));

        var (events, _) = await RunFlakyAsync(client, ResilienceConfig(streamIdleTimeoutSeconds: 0.3), [provider], (db, room) =>
        {
            db.PluginRegistryEntries.Add(new PluginRegistryEntry
            {
                Id = Guid.NewGuid(),
                Name = "writer",
                Kind = CountingWriteToolProvider.PluginKind,
                IsEnabled = true,
                ConfigJson = "{}"
            });
            room.PluginBindingsJson = """["writer"]""";
        });

        Assert.Empty(events.OfType<RunErrorEvent>());
        Assert.Equal(1, provider.Invocations);
        Assert.Contains("Issue created.", Assert.Single(events.OfType<BotMessageEndEvent>()).Content);
    }

    [Fact]
    public async Task RunRoomTurnAsync_StreamHangsAfterTool_StopsWithoutRepeatingWrite()
    {
        var provider = new CountingWriteToolProvider();
        var client = new FlakyChatClient(
            FlakyChatClient.ToolCall("call-1", CountingWriteToolProvider.ToolName),
            FlakyChatClient.Hang());

        var (events, _) = await RunFlakyAsync(client, ResilienceConfig(streamIdleTimeoutSeconds: 0.3), [provider], (db, room) =>
        {
            db.PluginRegistryEntries.Add(new PluginRegistryEntry
            {
                Id = Guid.NewGuid(),
                Name = "writer",
                Kind = CountingWriteToolProvider.PluginKind,
                IsEnabled = true,
                ConfigJson = "{}"
            });
            room.PluginBindingsJson = """["writer"]""";
        }).WaitAsync(TimeSpan.FromSeconds(15));

        Assert.Equal(1, provider.Invocations);
        Assert.Equal(2, client.StreamingCalls);
        Assert.Single(events.OfType<ToolCallEndEvent>());
        Assert.Contains("stopped sending data", Assert.Single(events.OfType<RunErrorEvent>()).Error);
        Assert.DoesNotContain(events.OfType<OrchestratorStatusEvent>(), e => e.Status == "retrying");
    }

    [Fact]
    public async Task RunRoomTurnAsync_UnavailableBoundMcpServer_ReportsDiscoveryFailure()
    {
        var client = new FlakyChatClient(FlakyChatClient.Text("Must not run without the configured tools."));
        var (events, _) = await RunFlakyAsync(client, ResilienceConfig(), [new Asterly.Api.Plugins.McpPluginProvider()], (db, room) =>
        {
            db.PluginRegistryEntries.Add(new PluginRegistryEntry
            {
                Id = Guid.NewGuid(),
                Name = "unavailable-server",
                Kind = Asterly.Api.Plugins.McpPluginProvider.PluginKind,
                EndpointOrCommand = $"missing-mcp-{Guid.NewGuid():N}",
                IsEnabled = true,
                ConfigJson = "{}"
            });
            room.PluginBindingsJson = """["unavailable-server"]""";
        });

        var error = Assert.Single(events.OfType<RunErrorEvent>()).Error;
        Assert.Contains("unavailable-server", error);
        Assert.Contains("MCP", error);
        Assert.Equal(0, client.StreamingCalls);
    }

    private sealed class CountingWriteToolProvider(TimeSpan delay = default) : Asterly.Api.Plugins.IBotPluginProvider
    {
        public const string PluginKind = "test:writer";
        public const string ToolName = "github_create_issue";
        private int _invocations;

        public int Invocations => _invocations;

        public string Kind => PluginKind;

        public IReadOnlyList<AITool> CreateTools(PluginRegistryEntry entry, ApprovalPolicy approvalPolicy) =>
            [AIFunctionFactory.Create(async (CancellationToken ct) =>
            {
                Interlocked.Increment(ref _invocations);
                await Task.Delay(delay, ct);
                return "Issue #1 created.";
            }, ToolName)];

        public Task<Asterly.Api.Plugins.PluginTestResult> TestConnectionAsync(PluginRegistryEntry entry, CancellationToken ct) =>
            Task.FromResult(new Asterly.Api.Plugins.PluginTestResult(true, "ok"));
    }

    /// <summary>Scripted bot client: each streaming call runs the next step; the selector always answers DONE.</summary>
    private sealed class FlakyChatClient(params Func<CancellationToken, IAsyncEnumerable<ChatResponseUpdate>>[] steps) : IChatClient
    {
        private int _calls;
        private int _responseCalls;

        public int StreamingCalls => Volatile.Read(ref _calls);

        /// <summary>Answers for non-streaming calls (selector, compaction) in order; DONE once exhausted.</summary>
        public Queue<Func<ChatResponse>> ResponseSteps { get; } = new();

        public int ResponseCalls => Volatile.Read(ref _responseCalls);

        public static Func<ChatResponse> Reply(string text) =>
            () => new ChatResponse(new Microsoft.Extensions.AI.ChatMessage(ChatRole.Assistant, text));

        public static Func<ChatResponse> Throw(Exception ex) => () => throw ex;

        public static Func<CancellationToken, IAsyncEnumerable<ChatResponseUpdate>> TextThenHang(string text) =>
            ct => TextThenHangAsync(text, ct);

        public static Func<CancellationToken, IAsyncEnumerable<ChatResponseUpdate>> Fail(Exception ex) => _ => FailAsync(ex);

        public static Func<CancellationToken, IAsyncEnumerable<ChatResponseUpdate>> Text(string text) => _ => TextAsync(text, null);

        public static Func<CancellationToken, IAsyncEnumerable<ChatResponseUpdate>> TextThenFail(string text, Exception ex) => _ => TextAsync(text, ex);

        public static Func<CancellationToken, IAsyncEnumerable<ChatResponseUpdate>> Hang() => HangAsync;

        public static Func<CancellationToken, IAsyncEnumerable<ChatResponseUpdate>> ToolCall(string callId, string name) =>
            _ => ToolCallAsync(callId, name);

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<Microsoft.Extensions.AI.ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _responseCalls);
            Func<ChatResponse>? step;
            lock (ResponseSteps)
            {
                ResponseSteps.TryDequeue(out step);
            }

            return Task.FromResult((step ?? Reply("DONE"))());
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<Microsoft.Extensions.AI.ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var index = Interlocked.Increment(ref _calls) - 1;
            return (index < steps.Length ? steps[index] : Text("ok"))(cancellationToken);
        }

        private static async IAsyncEnumerable<ChatResponseUpdate> FailAsync(Exception ex)
        {
            await Task.Yield();
            if (ex is not null)
            {
                throw ex;
            }

            yield break;
        }

        private static async IAsyncEnumerable<ChatResponseUpdate> TextAsync(string text, Exception? thenThrow)
        {
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, text);
            if (thenThrow is not null)
            {
                throw thenThrow;
            }
        }

        private static async IAsyncEnumerable<ChatResponseUpdate> TextThenHangAsync(string text, [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, text);
            await Task.Delay(Timeout.Infinite, ct);
        }

        private static async IAsyncEnumerable<ChatResponseUpdate> HangAsync([EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Delay(Timeout.Infinite, ct);
            yield break;
        }

        private static async IAsyncEnumerable<ChatResponseUpdate> ToolCallAsync(string callId, string name)
        {
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, [new FunctionCallContent(callId, name, new Dictionary<string, object?>())]);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
