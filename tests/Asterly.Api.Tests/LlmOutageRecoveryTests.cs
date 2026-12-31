using Asterly.Api.Orchestration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Asterly.Api.Tests;

public partial class GroupChatOrchestratorTests
{
    [Fact]
    public async Task RunRoomTurnAsync_PersistentTransientError_RecordsOutageAndPromisesResume()
    {
        var registry = new LlmOutageRegistry();
        var client = new FlakyChatClient(Enumerable.Repeat(FlakyChatClient.Fail(TransientError("503")), 5).ToArray());

        var (events, room) = await RunFlakyAsync(client, ResilienceConfig(maxAttempts: 3), outageRegistry: registry);

        Assert.Equal(room.Id, Assert.Single(registry.Snapshot()).RoomId);
        Assert.Contains("resume this room automatically", Assert.Single(events.OfType<RunErrorEvent>()).Error);
    }

    /// <summary>Issue 1084: what reading a response body throws when the network drops, unlike a refused connection.</summary>
    public static TheoryData<string> LostConnections => ["socket", "ended"];

    private static IOException LostConnection(string kind) => kind == "socket"
        ? new IOException(
            "Unable to read data from the transport connection: aborted.",
            new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionAborted))
        : new HttpIOException(HttpRequestError.ResponseEnded, "The response ended prematurely.");

    [Theory]
    [MemberData(nameof(LostConnections))]
    public async Task RunRoomTurnAsync_ConnectionLostWhileStreaming_RecordsOutageWithoutRetrying(string kind)
    {
        var registry = new LlmOutageRegistry();
        var client = new FlakyChatClient(FlakyChatClient.TextThenFail("Partial answer", LostConnection(kind)), FlakyChatClient.Text("never"));

        var (events, room) = await RunFlakyAsync(client, ResilienceConfig(maxAttempts: 3), outageRegistry: registry);

        Assert.Equal(1, client.StreamingCalls);
        Assert.Equal(room.Id, Assert.Single(registry.Snapshot()).RoomId);
        Assert.Contains("resume this room automatically", Assert.Single(events.OfType<RunErrorEvent>()).Error);
    }

    [Theory]
    [MemberData(nameof(LostConnections))]
    public async Task RunRoomTurnAsync_ConnectionLostBeforeTheFirstToken_IsRetried(string kind)
    {
        var client = new FlakyChatClient(FlakyChatClient.Fail(LostConnection(kind)), FlakyChatClient.Text("ok"));

        var (events, _) = await RunFlakyAsync(client, ResilienceConfig(maxAttempts: 3));

        Assert.Equal(2, client.StreamingCalls);
        Assert.Empty(events.OfType<RunErrorEvent>());
    }

    [Fact]
    public async Task RunRoomTurnAsync_IoErrorThatIsNotTheNetwork_IsNotAnOutage()
    {
        var registry = new LlmOutageRegistry();
        var client = new FlakyChatClient(FlakyChatClient.Fail(new IOException("The file is in use by another process.")), FlakyChatClient.Text("never"));

        await RunFlakyAsync(client, ResilienceConfig(maxAttempts: 3), outageRegistry: registry);

        Assert.Equal(1, client.StreamingCalls);
        Assert.Empty(registry.Snapshot());
    }

    [Fact]
    public async Task RunRoomTurnAsync_FailedRun_LeavesASystemEntryThatNeverReachesTheModelHistory()
    {
        var client = new FlakyChatClient(Enumerable.Repeat(FlakyChatClient.Fail(TransientError("503")), 5).ToArray());
        var persisted = new List<string>();
        var uncompacted = new List<string>();

        await RunFlakyAsync(client, ResilienceConfig(maxAttempts: 3), afterRun: db =>
        {
            persisted.AddRange(db.ChatMessages.Where(m => m.Role == "system").Select(m => m.Content));
            var room = db.ChatRooms.First();
            uncompacted.AddRange(RoomMemoryCompactor.QueryUncompacted(db, room).Select(m => m.Role));
        });

        Assert.Contains("LLM endpoint", Assert.Single(persisted));
        Assert.DoesNotContain("system", uncompacted);
    }

    [Fact]
    public async Task RunRoomTurnAsync_PersistentTransientError_RemembersTheBotThatWasSpeaking()
    {
        var registry = new LlmOutageRegistry();
        var client = new FlakyChatClient(Enumerable.Repeat(FlakyChatClient.Fail(TransientError("503")), 5).ToArray());

        await RunFlakyAsync(client, ResilienceConfig(maxAttempts: 3), outageRegistry: registry);

        Assert.Equal("BotA", Assert.Single(registry.Snapshot()).BotName);
    }

    [Fact]
    public async Task RunRoomTurnAsync_WithASenderName_StoresThePromptUnderThatName()
    {
        var client = new FlakyChatClient(FlakyChatClient.Text("ok"));

        var senders = new List<string>();
        await RunFlakyAsync(client, ResilienceConfig(), senderName: LlmOutageRecovery.ResumeSender,
            afterRun: db => senders.AddRange(db.ChatMessages.Where(m => m.Role == "user").Select(m => m.SenderName)));

        Assert.Equal(LlmOutageRecovery.ResumeSender, Assert.Single(senders));
    }

    [Fact]
    public void Registry_KeepsTheKnownBotWhenALaterFailureHasNone()
    {
        var registry = new LlmOutageRegistry();
        var room = Guid.NewGuid();

        registry.RecordFailure(room, "Developer");
        registry.RecordFailure(room);

        Assert.Equal("Developer", Assert.Single(registry.Snapshot()).BotName);
    }

    [Fact]
    public async Task RunRoomTurnAsync_NonTransientError_IsNotRecordedAsOutage()
    {
        var registry = new LlmOutageRegistry();
        var client = new FlakyChatClient(FlakyChatClient.Fail(TransientError("401")), FlakyChatClient.Text("never"));

        var (events, _) = await RunFlakyAsync(client, ResilienceConfig(), outageRegistry: registry);

        Assert.Empty(registry.Snapshot());
        Assert.DoesNotContain("automatically", Assert.Single(events.OfType<RunErrorEvent>()).Error);
    }

    [Fact]
    public async Task RunRoomTurnAsync_OutageRecoveryDisabled_DoesNotRecord()
    {
        var registry = new LlmOutageRegistry(enabled: false);
        var client = new FlakyChatClient(Enumerable.Repeat(FlakyChatClient.Fail(TransientError("503")), 5).ToArray());

        await RunFlakyAsync(client, ResilienceConfig(maxAttempts: 3), outageRegistry: registry);

        Assert.Empty(registry.Snapshot());
    }
}

internal sealed class ManualTimeProvider : TimeProvider
{
    private DateTimeOffset _now = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => _now;
    public void Advance(TimeSpan by) => _now += by;
}

public class LlmOutageRecoveryTests
{
    private static readonly LlmOutageRecoveryOptions Options = new(true, TimeSpan.FromSeconds(60), TimeSpan.FromHours(6), 3);

    private static Task Tick(
        LlmOutageRegistry registry,
        ManualTimeProvider time,
        Func<Guid, CancellationToken, Task<bool>> probe,
        Func<Guid, CancellationToken, Task> resume,
        Func<Guid, string, CancellationToken, Task>? giveUp = null) =>
        LlmOutageRecovery.TickAsync(
            registry, Options, time, probe, resume, giveUp ?? ((_, _, _) => Task.CompletedTask), NullLogger.Instance, CancellationToken.None);

    [Fact]
    public async Task Tick_EndpointStillDown_KeepsWaitingWithoutResuming()
    {
        var time = new ManualTimeProvider();
        var registry = new LlmOutageRegistry(time);
        var room = Guid.NewGuid();
        registry.RecordFailure(room);
        var resumed = new List<Guid>();

        await Tick(registry, time, (_, _) => Task.FromResult(false), (id, _) => { resumed.Add(id); return Task.CompletedTask; });

        Assert.Empty(resumed);
        Assert.Single(registry.Snapshot());
    }

    [Fact]
    public async Task Tick_EndpointBack_ResumesOnceAndClearsTheRoom()
    {
        var time = new ManualTimeProvider();
        var registry = new LlmOutageRegistry(time);
        var room = Guid.NewGuid();
        registry.RecordFailure(room);
        var resumed = new List<Guid>();

        await Tick(registry, time, (_, _) => Task.FromResult(true), (id, _) => { resumed.Add(id); return Task.CompletedTask; });

        Assert.Equal([room], resumed);
        Assert.Empty(registry.Snapshot());
    }

    [Fact]
    public async Task Tick_ResumedRunFailsAgain_StaysPendingAndCountsTheResume()
    {
        var time = new ManualTimeProvider();
        var registry = new LlmOutageRegistry(time);
        var room = Guid.NewGuid();
        registry.RecordFailure(room);

        await Tick(registry, time, (_, _) => Task.FromResult(true), (id, _) => { registry.RecordFailure(id); return Task.CompletedTask; });

        var pending = Assert.Single(registry.Snapshot());
        Assert.Equal(1, pending.Resumes);
    }

    [Fact]
    public async Task Tick_TooManyResumes_GivesUp()
    {
        var time = new ManualTimeProvider();
        var registry = new LlmOutageRegistry(time);
        var room = Guid.NewGuid();
        registry.RecordFailure(room);
        for (var i = 0; i < 3; i++)
        {
            await Tick(registry, time, (_, _) => Task.FromResult(true), (id, _) => { registry.RecordFailure(id); return Task.CompletedTask; });
        }

        var resumed = 0;
        var notes = new List<(Guid Room, string Text)>();
        await Tick(
            registry,
            time,
            (_, _) => Task.FromResult(true),
            (_, _) => { resumed++; return Task.CompletedTask; },
            (id, text, _) => { notes.Add((id, text)); return Task.CompletedTask; });

        Assert.Equal(0, resumed);
        Assert.Empty(registry.Snapshot());
        // Issue 1069: the room is told once, with the limit that was reached and what to do.
        var note = Assert.Single(notes);
        Assert.Equal(room, note.Room);
        Assert.Contains("automatic resumes (3)", note.Text);
        Assert.Contains("Send a message", note.Text);
    }

    [Fact]
    public async Task Tick_GiveUpNoteCannotBeSaved_StillHandlesTheOtherRooms()
    {
        var time = new ManualTimeProvider();
        var registry = new LlmOutageRegistry(time);
        registry.RecordFailure(Guid.NewGuid());
        registry.RecordFailure(Guid.NewGuid());
        time.Advance(TimeSpan.FromHours(7));
        var attempts = 0;

        await Tick(
            registry,
            time,
            (_, _) => Task.FromResult(false),
            (_, _) => Task.CompletedTask,
            (_, _, _) => { attempts++; throw new InvalidOperationException("database is locked"); });

        Assert.Equal(2, attempts);
        Assert.Empty(registry.Snapshot());
    }

    [Fact]
    public async Task Tick_OutageLongerThanMaxWait_GivesUpWithoutProbing()
    {
        var time = new ManualTimeProvider();
        var registry = new LlmOutageRegistry(time);
        registry.RecordFailure(Guid.NewGuid());
        time.Advance(TimeSpan.FromHours(7));
        var probes = 0;
        var notes = new List<string>();

        await Tick(
            registry,
            time,
            (_, _) => { probes++; return Task.FromResult(true); },
            (_, _) => Task.CompletedTask,
            (_, text, _) => { notes.Add(text); return Task.CompletedTask; });

        Assert.Equal(0, probes);
        Assert.Empty(registry.Snapshot());
        Assert.Contains("360 minutes", Assert.Single(notes));
    }

    [Fact]
    public async Task Tick_ResumeThrows_DoesNotCrashTheLoop()
    {
        var time = new ManualTimeProvider();
        var registry = new LlmOutageRegistry(time);
        registry.RecordFailure(Guid.NewGuid());

        await Tick(registry, time, (_, _) => Task.FromResult(true), (_, _) => throw new InvalidOperationException("boom"));

        Assert.True(true);
    }

    // Issue 1068: one failing probe must not take the host down with it.
    [Fact]
    public async Task Tick_ProbeThrows_LogsAWarningAndStillProbesTheOtherRooms()
    {
        var time = new ManualTimeProvider();
        var registry = new LlmOutageRegistry(time);
        var logger = new RecordingLogger();
        var brokenRoom = Guid.NewGuid();
        var waitingRoom = Guid.NewGuid();
        registry.RecordFailure(brokenRoom);
        registry.RecordFailure(waitingRoom);
        var probed = new List<Guid>();
        var resumed = new List<Guid>();

        await LlmOutageRecovery.TickAsync(
            registry,
            Options,
            time,
            (roomId, _) =>
            {
                probed.Add(roomId);
                return roomId == brokenRoom
                    ? throw new InvalidOperationException("database is locked")
                    : Task.FromResult(false);
            },
            (roomId, _) =>
            {
                resumed.Add(roomId);
                return Task.CompletedTask;
            },
            (_, _, _) => Task.CompletedTask,
            logger,
            CancellationToken.None);

        Assert.Contains(brokenRoom, probed);
        Assert.Contains(waitingRoom, probed);
        Assert.Empty(resumed);
        // Both rooms stay pending: the failed probe neither resumed nor gave up on its room.
        var stillWaiting = registry.Snapshot();
        Assert.Equal(2, stillWaiting.Count);
        Assert.Contains(stillWaiting, p => p.RoomId == brokenRoom);
        Assert.Contains(stillWaiting, p => p.RoomId == waitingRoom);
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task Service_CancelledWhileWaiting_EndsWithoutLoggingAFailure()
    {
        var logger = new RecordingLogger();
        var provider = new ServiceCollection().BuildServiceProvider();
        // Default options: enabled, so the loop really starts, with a 60 s interval no test waits for.
        var service = new LlmOutageRecoveryService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            new LlmOutageRegistry(),
            new ConfigurationBuilder().Build(),
            new ListLoggerAdapter(logger));
        using var stopping = new CancellationTokenSource();

        await service.StartAsync(stopping.Token);
        stopping.Cancel();
        await service.StopAsync(CancellationToken.None);

        Assert.DoesNotContain(logger.Entries, e => e.Level >= LogLevel.Warning);
    }

    /// <summary>Keeps the level and exception, so a test need not match the wording of a log message.</summary>
    private sealed class RecordingLogger : ILogger
    {
        public List<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception), exception));
    }

    private sealed class ListLoggerAdapter(RecordingLogger inner) : ILogger<LlmOutageRecoveryService>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => inner.BeginScope(state);

        public bool IsEnabled(LogLevel logLevel) => inner.IsEnabled(logLevel);

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            inner.Log(logLevel, eventId, state, exception, formatter);
    }

    [Fact]
    public void Options_DefaultsAndOverrides()
    {
        var defaults = LlmOutageRecoveryOptions.Read(null);
        Assert.True(defaults.Enabled);
        Assert.Equal(TimeSpan.FromSeconds(60), defaults.ProbeInterval);
        Assert.Equal(3, defaults.MaxResumes);

        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Resilience:OutageRecovery:Enabled"] = "false",
            ["Resilience:OutageRecovery:ProbeIntervalSeconds"] = "15"
        }).Build();
        var custom = LlmOutageRecoveryOptions.Read(config);
        Assert.False(custom.Enabled);
        Assert.Equal(TimeSpan.FromSeconds(15), custom.ProbeInterval);
    }
}
