using System.Collections.Concurrent;
using Asterly.Api.Bridges;
using Asterly.Api.Orchestration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Asterly.Api.Tests;

public sealed class ChatBridgeRevisionTests
{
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
            store, provider, runs, new FakeRoomReader(), NullLogger<ChatBridgeMessageProcessor>.Instance);

        await processor.ProcessAsync(new ChatBridgeUpdate(1, 42, "start work"), CancellationToken.None);
        await orchestrator.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(runs.IsRunning(roomId));

        await processor.ProcessAsync(new ChatBridgeUpdate(2, 42, "/status"), CancellationToken.None);
        Assert.Contains(provider.Messages, message => message.Contains("run active: yes", StringComparison.Ordinal));

        await processor.ProcessAsync(new ChatBridgeUpdate(3, 42, "another request"), CancellationToken.None);
        Assert.Contains(provider.Messages, message => message.Contains("Room busy", StringComparison.Ordinal));
        Assert.True(runs.IsRunning(roomId));

        await processor.ProcessAsync(new ChatBridgeUpdate(4, 42, "/stop"), CancellationToken.None);
        await orchestrator.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Contains(provider.Messages, message => message == "Run stopped.");
    }

    [Fact]
    public async Task UpdateIsCheckedAgainstFreshAllowlistAfterPollHasReturned()
    {
        var provider = new RecordingProvider();
        var store = new MemoryConfigStore(new ChatBridgeConfig(true, [42], Guid.NewGuid(), "token"));
        await using var runs = EmptyRuns();
        var processor = new ChatBridgeMessageProcessor(
            store, provider, runs, new FakeRoomReader(), NullLogger<ChatBridgeMessageProcessor>.Instance);

        await store.PatchAsync(current => current with { AllowedChatIds = [73] }, CancellationToken.None);
        await processor.ProcessAsync(new ChatBridgeUpdate(1, 42, "should be ignored"), CancellationToken.None);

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
            store, provider, runs, new FakeRoomReader(), NullLogger<ChatBridgeMessageProcessor>.Instance);

        await store.PatchAsync(current => current with
        {
            AllowedChatIds = [73],
            BotToken = "new-token",
            Enabled = true,
            WriteEnabled = false,
        }, CancellationToken.None);
        await processor.ProcessAsync(new ChatBridgeUpdate(2, 99, "/pair PAIR-CODE"), CancellationToken.None);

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
            store, provider, runs, new FakeRoomReader(), NullLogger<ChatBridgeMessageProcessor>.Instance);

        await processor.ProcessAsync(new ChatBridgeUpdate(1, 42, "start work"), CancellationToken.None);

        Assert.Contains("Room runs are disabled for Telegram.", provider.Messages);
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
            store, provider, runs, new FakeRoomReader(), NullLogger<ChatBridgeMessageProcessor>.Instance);

        for (var attempt = 0; attempt < ChatBridgePairing.MaxFailedAttempts; attempt++)
        {
            await processor.ProcessAsync(new ChatBridgeUpdate(attempt + 1, 99, "/pair WRONG-CODE"), CancellationToken.None);
        }

        var updated = await store.GetAsync(CancellationToken.None);
        Assert.Null(updated.PairingCodeHash);
        Assert.Null(updated.PairingExpiresAt);
        await processor.ProcessAsync(new ChatBridgeUpdate(99, 99, "/pair PAIR-CODE"), CancellationToken.None);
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

        public Task<IReadOnlyList<ChatBridgeUpdate>> GetUpdatesAsync(long offset, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ChatBridgeUpdate>>([]);

        public Task SendTextAsync(long chatId, string text, CancellationToken ct)
        {
            Sent.Enqueue(text);
            return Task.CompletedTask;
        }
    }

    private sealed class FakeRoomReader : IChatBridgeRoomReader
    {
        public Task<string> GetStatusAsync(Guid? roomId, bool isRunning, CancellationToken ct) =>
            Task.FromResult($"Room: test; run active: {(isRunning ? "yes" : "no")}; last bot: none");

        public Task<Guid?> FindRoomAsync(string name, CancellationToken ct) => Task.FromResult<Guid?>(Guid.NewGuid());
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
            using var registration = ct.Register(() => Cancelled.TrySetResult());
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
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
