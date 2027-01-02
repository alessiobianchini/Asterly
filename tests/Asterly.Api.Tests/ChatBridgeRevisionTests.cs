using System.Collections.Concurrent;
using Asterly.Api.Bridges;
using Asterly.Api.Data;
using Asterly.Api.Orchestration;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Asterly.Api.Tests;

public sealed class ChatBridgeRevisionTests
{
    [Fact]
    public async Task StartingRoomRunWritesTelegramAudit()
    {
        await using var scenario = new AuditScenario(new ChatBridgeConfig(true, [42], Guid.NewGuid(), "secret-token", WriteEnabled: true));
        await scenario.Processor.ProcessAsync(PrivateUpdate(1, 42, "private message text"), CancellationToken.None);
        await scenario.Audit.Recorded.Task.WaitAsync(TimeSpan.FromSeconds(30));
        AssertAudit(scenario.Audit, "run", 42);
    }

    [Fact]
    public async Task AuditFailurePreventsStartingRoomRun()
    {
        var roomId = Guid.NewGuid();
        var provider = new RecordingProvider();
        var orchestrator = new BlockingOrchestrator();
        await using var services = new ServiceCollection()
            .AddScoped<IGroupChatOrchestrator>(_ => orchestrator)
            .BuildServiceProvider();
        await using var runs = new ChatBridgeRunManager(
            services.GetRequiredService<IServiceScopeFactory>(), provider, NullLogger<ChatBridgeRunManager>.Instance);
        var processor = new ChatBridgeMessageProcessor(
            new MemoryConfigStore(new ChatBridgeConfig(true, [42], roomId, "token", WriteEnabled: true)),
            provider, runs, new FakeRoomReader(), NullLogger<ChatBridgeMessageProcessor>.Instance, new FailingAudit());

        var error = await Record.ExceptionAsync(() =>
            processor.ProcessAsync(PrivateUpdate(1, 42, "request"), CancellationToken.None));

        Assert.Null(error);
        await provider.FirstMessageSent.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.False(orchestrator.Started.Task.IsCompleted);
        Assert.Contains("The room could not complete the request.", provider.Messages);
    }

    [Fact]
    public async Task StopWritesTelegramAudit()
    {
        await using var scenario = new AuditScenario(new ChatBridgeConfig(true, [42], Guid.NewGuid(), "secret-token"));
        await scenario.Processor.ProcessAsync(PrivateUpdate(1, 42, "/stop"), CancellationToken.None);
        AssertAudit(scenario.Audit, "stop", 42);
    }

    [Fact]
    public async Task RoomSwitchWritesTelegramAudit()
    {
        var allowed = Guid.NewGuid();
        await using var scenario = new AuditScenario(
            new ChatBridgeConfig(true, [42], Guid.NewGuid(), "secret-token", AllowedRoomIds: [allowed]), allowed);
        await scenario.Processor.ProcessAsync(PrivateUpdate(1, 42, "/room test"), CancellationToken.None);
        AssertAudit(scenario.Audit, "room", 42);
    }

    [Fact]
    public async Task SuccessfulPairWritesTelegramAudit()
    {
        var pairing = ChatBridgePairing.Create("PAIR-CODE", DateTimeOffset.UtcNow, TimeSpan.FromMinutes(10));
        await using var scenario = new AuditScenario(new ChatBridgeConfig(
            true, [], Guid.NewGuid(), "secret-token", pairing.CodeHash, pairing.ExpiresAt));
        await scenario.Processor.ProcessAsync(PrivateUpdate(1, 42, "/pair PAIR-CODE"), CancellationToken.None);
        AssertAudit(scenario.Audit, "pair", 42);
    }

    [Fact]
    public async Task UnallowlistedCommandAndFailedPairAreSentToRefusalAudit()
    {
        var pairing = ChatBridgePairing.Create("PAIR-CODE", DateTimeOffset.UtcNow, TimeSpan.FromMinutes(10));
        await using var scenario = new AuditScenario(new ChatBridgeConfig(
            true, [], Guid.NewGuid(), "secret-token", pairing.CodeHash, pairing.ExpiresAt));
        await scenario.Processor.ProcessAsync(PrivateUpdate(1, 42, "/status"), CancellationToken.None);
        await scenario.Processor.ProcessAsync(PrivateUpdate(2, 73, "/pair WRONG"), CancellationToken.None);
        Assert.Contains(scenario.Audit.Entries, entry => entry.ChatId == 42 && entry.Refused);
        Assert.Contains(scenario.Audit.Entries, entry => entry.ChatId == 73 && entry.Refused);
    }

    [Fact]
    public async Task AuditPersistsSourceAndThrottlesRefusalsAcrossInstances()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var services = new ServiceCollection()
            .AddDbContext<AsterlyDbContext>(options => options.UseSqlite(connection))
            .BuildServiceProvider();
        await using (var scope = services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<AsterlyDbContext>().Database.EnsureCreatedAsync();
        }

        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        await new ChatBridgeAudit(scopes).RecordAsync("run", null, 42, false, CancellationToken.None);
        await new ChatBridgeAudit(scopes).RecordAsync("status", null, 42, true, CancellationToken.None);
        await new ChatBridgeAudit(scopes).RecordAsync("pair", null, 42, true, CancellationToken.None);

        await using var readScope = services.CreateAsyncScope();
        var entries = await readScope.ServiceProvider.GetRequiredService<AsterlyDbContext>()
            .AuditEntries.AsNoTracking().ToListAsync();
        Assert.Equal(2, entries.Count);
        Assert.All(entries, entry =>
        {
            Assert.Equal("Telegram", entry.Actor);
            Assert.Equal("42", entry.Target);
            Assert.DoesNotContain("private message text", entry.Detail);
            Assert.DoesNotContain("secret-token", entry.Detail);
        });
        Assert.Single(entries, entry => entry.Outcome == "refused");
        var previousRefusal = entries.Single(entry => entry.Outcome == "refused");
        previousRefusal.CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-61);
        var db = readScope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
        db.AuditEntries.Update(previousRefusal);
        await db.SaveChangesAsync();

        await new ChatBridgeAudit(scopes).RecordAsync("pair", null, 42, true, CancellationToken.None);
        Assert.Equal(2, await db.AuditEntries.CountAsync(entry => entry.Outcome == "refused"));
    }

    [Fact]
    public async Task RoomSwitchRefusesRoomOutsideAllowedList()
    {
        var bound = Guid.NewGuid();
        await using var scenario = new AuditScenario(
            new ChatBridgeConfig(true, [42], bound, "token", AllowedRoomIds: [Guid.NewGuid()]),
            Guid.NewGuid());

        await scenario.Processor.ProcessAsync(PrivateUpdate(1, 42, "/room other"), CancellationToken.None);

        Assert.Equal(bound, (await scenario.Store.GetAsync(CancellationToken.None)).BoundRoomId);
        Assert.Contains("Room not found or not allowed.", scenario.Provider.Messages);
    }

    [Fact]
    public async Task RoomSwitchAcceptsRoomInAllowedList()
    {
        var allowed = Guid.NewGuid();
        await using var scenario = new AuditScenario(
            new ChatBridgeConfig(true, [42], Guid.NewGuid(), "token", AllowedRoomIds: [allowed]), allowed);

        await scenario.Processor.ProcessAsync(PrivateUpdate(1, 42, "/room allowed"), CancellationToken.None);

        Assert.Equal(allowed, (await scenario.Store.GetAsync(CancellationToken.None)).BoundRoomId);
        Assert.Contains("Room switched.", scenario.Provider.Messages);
    }

    [Fact]
    public async Task RoomSwitchRefusesWhenAllowedListIsEmpty()
    {
        var bound = Guid.NewGuid();
        await using var scenario = new AuditScenario(new ChatBridgeConfig(true, [42], bound, "token"), bound);

        await scenario.Processor.ProcessAsync(PrivateUpdate(1, 42, "/room bound"), CancellationToken.None);

        Assert.Contains("Room not found or not allowed.", scenario.Provider.Messages);
    }

    [Fact]
    public async Task RoomSwitchAllowsBoundRoomWhenAllowedListIsNonempty()
    {
        var bound = Guid.NewGuid();
        await using var scenario = new AuditScenario(
            new ChatBridgeConfig(true, [42], bound, "token", AllowedRoomIds: [Guid.NewGuid()]), bound);

        await scenario.Processor.ProcessAsync(PrivateUpdate(1, 42, "/room bound"), CancellationToken.None);

        Assert.Contains("Room switched.", scenario.Provider.Messages);
    }

    [Theory]
    [InlineData("/status")]
    [InlineData("/stop")]
    [InlineData("/pair PAIR-CODE")]
    [InlineData("start work")]
    public async Task GroupChatIsIgnoredEvenWhenAllowlisted(string text)
    {
        var pairing = ChatBridgePairing.Create("PAIR-CODE", DateTimeOffset.UtcNow, TimeSpan.FromMinutes(10));
        var roomId = Guid.NewGuid();
        await using var scenario = new AuditScenario(new ChatBridgeConfig(
            true, [42], roomId, "token", pairing.CodeHash, pairing.ExpiresAt, WriteEnabled: true));

        await scenario.Processor.ProcessAsync(new ChatBridgeUpdate(1, 42, text, ChatType: "group"), CancellationToken.None);

        Assert.Empty(scenario.Provider.Messages);
        Assert.Empty(scenario.Audit.Entries);
        Assert.Equal(pairing.CodeHash, (await scenario.Store.GetAsync(CancellationToken.None)).PairingCodeHash);
        Assert.False(scenario.IsRunning(roomId));
    }

    private static void AssertAudit(RecordingAudit audit, string action, long chatId)
    {
        var entry = Assert.Single(audit.Entries);
        Assert.Equal(action, entry.Action);
        Assert.Equal(chatId, entry.ChatId);
        Assert.False(entry.Refused);
    }

    private static ChatBridgeUpdate PrivateUpdate(long id, long chatId, string text) =>
        new(id, chatId, text, ChatType: "private");

    private sealed class AuditScenario : IAsyncDisposable
    {
        private readonly ChatBridgeRunManager _runs;
        public RecordingAudit Audit { get; } = new();
        public ChatBridgeMessageProcessor Processor { get; }
        public MemoryConfigStore Store { get; }
        public RecordingProvider Provider { get; } = new();
        public bool IsRunning(Guid roomId) => _runs.IsRunning(roomId);

        public AuditScenario(ChatBridgeConfig config, Guid? roomToFind = null)
        {
            _runs = EmptyRuns();
            Store = new MemoryConfigStore(config);
            Processor = new ChatBridgeMessageProcessor(
                Store, Provider, _runs, new FakeRoomReader(roomToFind),
                NullLogger<ChatBridgeMessageProcessor>.Instance, Audit);
        }

        public ValueTask DisposeAsync() => _runs.DisposeAsync();
    }

    private sealed class RecordingAudit : IChatBridgeAudit
    {
        public List<(string Action, long ChatId, bool Refused)> Entries { get; } = [];
        public TaskCompletionSource Recorded { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task RecordAsync(string action, Guid? roomId, long chatId, bool refused, CancellationToken ct)
        {
            Entries.Add((action, chatId, refused));
            Recorded.TrySetResult();
            return Task.CompletedTask;
        }
    }

    private sealed class FailingAudit : IChatBridgeAudit
    {
        public Task RecordAsync(string action, Guid? roomId, long chatId, bool refused, CancellationToken ct) =>
            Task.FromException(new InvalidOperationException("Audit unavailable."));
    }

    [Fact]
    public async Task PollingHandlesStatusStopAndBusyWhileRoomRunIsStillActive()
    {
        var roomId = Guid.NewGuid();
        var provider = new RecordingProvider();
        var orchestrator = new BlockingOrchestrator();
        var services = new ServiceCollection()
            .AddScoped<IGroupChatOrchestrator>(_ => orchestrator)
            .BuildServiceProvider();
        await using var runs = new ChatBridgeRunManager(
            services.GetRequiredService<IServiceScopeFactory>(), provider, NullLogger<ChatBridgeRunManager>.Instance);
        var store = new MemoryConfigStore(new ChatBridgeConfig(
            true, [42], roomId, "secret-token", WriteEnabled: true));
        var processor = new ChatBridgeMessageProcessor(
            store, provider, runs, new FakeRoomReader(), NullLogger<ChatBridgeMessageProcessor>.Instance, new RecordingAudit());

        await processor.ProcessAsync(PrivateUpdate(1, 42, "start work"), CancellationToken.None);
        await orchestrator.Started.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(runs.IsRunning(roomId));

        await processor.ProcessAsync(PrivateUpdate(2, 42, "/status"), CancellationToken.None);
        Assert.Contains(provider.Messages, message => message.Contains("run active: yes", StringComparison.Ordinal));

        await processor.ProcessAsync(PrivateUpdate(3, 42, "another request"), CancellationToken.None);
        Assert.Contains(provider.Messages, message => message.Contains("Room busy", StringComparison.Ordinal));
        Assert.True(runs.IsRunning(roomId));

        await processor.ProcessAsync(PrivateUpdate(4, 42, "/stop"), CancellationToken.None);
        await orchestrator.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Contains(provider.Messages, message => message == "Run stopped.");
    }

    [Fact]
    public async Task UpdateIsCheckedAgainstFreshAllowlistAfterPollHasReturned()
    {
        var provider = new RecordingProvider();
        var store = new MemoryConfigStore(new ChatBridgeConfig(true, [42], Guid.NewGuid(), "token"));
        await using var runs = EmptyRuns();
        var processor = new ChatBridgeMessageProcessor(
            store, provider, runs, new FakeRoomReader(), NullLogger<ChatBridgeMessageProcessor>.Instance, new RecordingAudit());

        await store.PatchAsync(current => current with { AllowedChatIds = [73] }, CancellationToken.None);
        await processor.ProcessAsync(PrivateUpdate(1, 42, "should be ignored"), CancellationToken.None);

        Assert.Equal(1, store.LoadCount);
        Assert.Empty(provider.Messages);
    }

    [Fact]
    public async Task PairingPatchesLatestSettingsWithoutResurrectingRemovedChatsOrOverwritingToken()
    {
        var now = DateTimeOffset.UtcNow;
        var pairing = ChatBridgePairing.Create("PAIR-CODE", now, TimeSpan.FromMinutes(10));
        var provider = new RecordingProvider();
        var store = new MemoryConfigStore(new ChatBridgeConfig(
            true, [42], Guid.NewGuid(), "old-token", pairing.CodeHash, pairing.ExpiresAt));
        await using var runs = EmptyRuns();
        var processor = new ChatBridgeMessageProcessor(
            store, provider, runs, new FakeRoomReader(), NullLogger<ChatBridgeMessageProcessor>.Instance, new RecordingAudit());

        await store.PatchAsync(current => current with
        {
            AllowedChatIds = [73],
            BotToken = "new-token",
            Enabled = true,
            WriteEnabled = false,
        }, CancellationToken.None);
        await processor.ProcessAsync(PrivateUpdate(2, 99, "/pair PAIR-CODE"), CancellationToken.None);

        var updated = await store.GetAsync(CancellationToken.None);
        Assert.Equal([73L, 99L], updated.AllowedChatIds);
        Assert.Equal("new-token", updated.BotToken);
        Assert.True(updated.Enabled);
        Assert.False(updated.WriteEnabled);
    }

    [Fact]
    public async Task PlainMessagesAreRejectedUntilWriteAccessIsExplicitlyEnabled()
    {
        var provider = new RecordingProvider();
        var store = new MemoryConfigStore(new ChatBridgeConfig(true, [42], Guid.NewGuid(), "token"));
        await using var runs = EmptyRuns();
        var processor = new ChatBridgeMessageProcessor(
            store, provider, runs, new FakeRoomReader(), NullLogger<ChatBridgeMessageProcessor>.Instance, new RecordingAudit());

        await processor.ProcessAsync(PrivateUpdate(1, 42, "start work"), CancellationToken.None);

        Assert.Contains("Room runs are disabled for Telegram.", provider.Messages);
    }

    [Theory]
    [InlineData("NEEDS-USER: approve the release")]
    [InlineData("Checked the backlog first.\n\nNEEDS-USER: approve the release")]
    [InlineData("Checked the backlog first.\n\nneeds-user: approve the release")]
    public async Task ReplyThatStopsTheRoomAutomation_IsAlwaysNotified(string reply)
    {
        var roomId = Guid.NewGuid();
        Assert.Equal(AutomationAction.Blocked, RoomAutomation.Decide(
            new RoomAutomationRoom("room", 30, "check", 10, 6, 6), DateTimeOffset.UtcNow, runActive: false,
            [new AutomationMessage("assistant", reply, DateTimeOffset.UtcNow.AddHours(-1))]));

        var item = new BotMessageEndEvent(
            roomId, Guid.NewGuid(), Guid.NewGuid(), "bot", reply, null, null, DateTimeOffset.UtcNow);
        var published = new List<OrchestratorEvent>();
        var feed = new RunNotificationFeed();
        feed.Published += published.Add;
        feed.Publish(item);
        var provider = new RecordingProvider();
        await new ChatBridgeNotificationForwarder(
            new MemoryConfigStore(new ChatBridgeConfig(true, [42], roomId, "token")),
            provider,
            NullLogger<ChatBridgeNotificationForwarder>.Instance).ForwardAsync(item, CancellationToken.None);

        Assert.Equal([item], published);
        Assert.Equal([reply], provider.Messages);
    }

    [Fact]
    public async Task ReadOnlyNotificationPathForwardsNeedsUserApprovalsAndFailures()
    {
        var roomId = Guid.NewGuid();
        var provider = new RecordingProvider();
        var store = new MemoryConfigStore(new ChatBridgeConfig(true, [42], roomId, "token"));
        var forwarder = new ChatBridgeNotificationForwarder(
            store, provider, NullLogger<ChatBridgeNotificationForwarder>.Instance);

        await forwarder.ForwardAsync(
            new BotMessageEndEvent(roomId, Guid.NewGuid(), Guid.NewGuid(), "bot", "NEEDS-USER: please review",
                null, null, DateTimeOffset.UtcNow),
            CancellationToken.None);
        await forwarder.ForwardAsync(
            new ApprovalRequiredEvent(roomId, Guid.NewGuid(), Guid.NewGuid(), "bot", "Tool approval",
                "review", "external write", DateTimeOffset.UtcNow),
            CancellationToken.None);
        await forwarder.ForwardAsync(
            new RunErrorEvent(roomId, "private failure detail", DateTimeOffset.UtcNow),
            CancellationToken.None);

        Assert.Equal(3, provider.Messages.Length);
        Assert.Contains("NEEDS-USER:", provider.Messages[0]);
        Assert.Contains("cannot approve tool calls", provider.Messages[1]);
        Assert.Contains("run failed", provider.Messages[2]);
        Assert.DoesNotContain("private failure detail", provider.Messages[2]);
    }

    [Fact]
    public async Task FiveFailedPairingAttemptsInvalidateThatCode()
    {
        var now = DateTimeOffset.UtcNow;
        var pairing = ChatBridgePairing.Create("PAIR-CODE", now, TimeSpan.FromMinutes(10));
        var provider = new RecordingProvider();
        var store = new MemoryConfigStore(new ChatBridgeConfig(
            true, [], Guid.NewGuid(), "token", pairing.CodeHash, pairing.ExpiresAt));
        await using var runs = EmptyRuns();
        var processor = new ChatBridgeMessageProcessor(
            store, provider, runs, new FakeRoomReader(), NullLogger<ChatBridgeMessageProcessor>.Instance, new RecordingAudit());

        for (var attempt = 0; attempt < ChatBridgePairing.MaxFailedAttempts; attempt++)
        {
            await processor.ProcessAsync(PrivateUpdate(attempt + 1, 99, "/pair WRONG-CODE"), CancellationToken.None);
        }

        var updated = await store.GetAsync(CancellationToken.None);
        Assert.Null(updated.PairingCodeHash);
        Assert.Null(updated.PairingExpiresAt);
        await processor.ProcessAsync(PrivateUpdate(99, 99, "/pair PAIR-CODE"), CancellationToken.None);
        Assert.DoesNotContain(99L, (await store.GetAsync(CancellationToken.None)).AllowedChatIds);
    }

    [Fact]
    public void RandomPairingCodeUsesAtLeastEightRandomBytesInReadableAlphabet()
    {
        var created = ChatBridgePairing.CreateRandom(DateTimeOffset.UtcNow, TimeSpan.FromMinutes(10));

        Assert.True(created.Code.Length >= 13);
        Assert.All(created.Code, character => Assert.Contains(character, "0123456789ABCDEFGHJKMNPQRSTVWXYZ"));
        Assert.True(created.Pairing.TryMatch(created.Code, DateTimeOffset.UtcNow));
    }

    private static ChatBridgeRunManager EmptyRuns()
    {
        var services = new ServiceCollection()
            .AddScoped<IGroupChatOrchestrator>(_ => new BlockingOrchestrator())
            .BuildServiceProvider();
        return new ChatBridgeRunManager(
            services.GetRequiredService<IServiceScopeFactory>(),
            new RecordingProvider(),
            NullLogger<ChatBridgeRunManager>.Instance);
    }

    private sealed class MemoryConfigStore(ChatBridgeConfig initial) : IChatBridgeConfigStore
    {
        private readonly SemaphoreSlim _gate = new(1, 1);
        private ChatBridgeConfig _config = initial;
        public int LoadCount { get; private set; }

        public async Task<ChatBridgeConfig> GetAsync(CancellationToken ct)
        {
            await _gate.WaitAsync(ct);
            try { LoadCount++; return _config; }
            finally { _gate.Release(); }
        }

        public async Task<ChatBridgeConfig> PatchAsync(
            Func<ChatBridgeConfig, ChatBridgeConfig> patch,
            CancellationToken ct)
        {
            await _gate.WaitAsync(ct);
            try { return _config = patch(_config); }
            finally { _gate.Release(); }
        }
    }

    private sealed class RecordingProvider : IChatBridgeProvider
    {
        public ConcurrentQueue<string> Sent { get; } = new();
        public string[] Messages => Sent.ToArray();
        public TaskCompletionSource FirstMessageSent { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<IReadOnlyList<ChatBridgeUpdate>> GetUpdatesAsync(long offset, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ChatBridgeUpdate>>([]);

        public Task SendTextAsync(long chatId, string text, CancellationToken ct)
        {
            Sent.Enqueue(text);
            FirstMessageSent.TrySetResult();
            return Task.CompletedTask;
        }
    }

    private sealed class FakeRoomReader(Guid? roomToFind = null) : IChatBridgeRoomReader
    {
        public Task<string> GetStatusAsync(Guid? roomId, bool isRunning, CancellationToken ct) =>
            Task.FromResult($"Room: test; run active: {(isRunning ? "yes" : "no")}; last bot: none");

        public Task<Guid?> FindRoomAsync(string name, CancellationToken ct) => Task.FromResult<Guid?>(roomToFind ?? Guid.NewGuid());
    }

    private sealed class BlockingOrchestrator : IGroupChatOrchestrator
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async IAsyncEnumerable<OrchestratorEvent> RunRoomTurnAsync(
            Guid roomId,
            string userMessage,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default,
            bool replaceActiveRun = false,
            string senderName = "User")
        {
            Started.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            finally
            {
                // Signal from iterator teardown, not a second token callback that can race its disposal.
                if (ct.IsCancellationRequested)
                {
                    Cancelled.TrySetResult();
                }
            }
            yield break;
        }

        public Task<bool> ResolveApprovalAsync(
            Guid approvalId,
            bool approved,
            string? comment,
            CancellationToken ct = default,
            string? clientIp = null) => Task.FromResult(false);

        public bool CancelRoomRun(Guid roomId) => true;
    }
}
