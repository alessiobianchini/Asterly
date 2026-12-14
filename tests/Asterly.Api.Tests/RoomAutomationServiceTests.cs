using Asterly.Api.Data;
using Asterly.Api.Orchestration;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace Asterly.Api.Tests;

// Issue 559, part 2: a default install lists no Automation:Rooms, so the loop has to start anyway, otherwise the
// per-room switch saved by the settings form is never read and turning the heartbeat on does nothing, restart or not.
// These tests drive the real ExecuteAsync, not the helpers, because the bug was in the start-up gate.
public partial class GroupChatOrchestratorTests
{
    private static readonly DateTimeOffset AutomationNow = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

    /// <summary>
    /// A time provider whose timers fire on a short real interval while the clock stays frozen. The loop under test is
    /// a PeriodicTimer, so a tick must arrive for the assertion to run; nothing here asserts a duration, so the only
    /// timing dependence is "a tick eventually arrives", which is what makes the check deterministic in outcome.
    /// </summary>
    private sealed class FastTickTimeProvider : TimeProvider
    {
        private static readonly TimeSpan TickEvery = TimeSpan.FromMilliseconds(10);

        /// <summary>Whether the automation loop ever armed a timer: the disabled path returns before it does.</summary>
        public bool TimerArmed { get; private set; }

        public override DateTimeOffset GetUtcNow() => AutomationNow;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            TimerArmed = true;
            return new FastTimer(callback, state);
        }

        private sealed class FastTimer : ITimer
        {
            private readonly System.Threading.Timer _timer;
            private bool _disposed;

            public FastTimer(TimerCallback callback, object? state) =>
                _timer = new System.Threading.Timer(_ => callback(state), null, TickEvery, TickEvery);

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                if (_disposed)
                {
                    return false;
                }

                // dueTime and period are the loop's own 60 s tick; replaced by the short one so the test does not wait on it.
                _timer.Change(TickEvery, TickEvery);
                return true;
            }

            public void Dispose()
            {
                _disposed = true;
                _timer.Dispose();
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class RecordingAutomationOrchestrator(
        TaskCompletionSource<(Guid RoomId, string Message)> turn) : IGroupChatOrchestrator
    {
        public IAsyncEnumerable<OrchestratorEvent> RunRoomTurnAsync(
            Guid roomId, string userMessage, CancellationToken ct = default, bool replaceActiveRun = false,
            string senderName = "User")
        {
            turn.TrySetResult((roomId, userMessage));
            return NoEvents();

            static async IAsyncEnumerable<OrchestratorEvent> NoEvents()
            {
                await Task.CompletedTask;
                yield break;
            }
        }

        public Task<bool> ResolveApprovalAsync(
            Guid approvalId, bool approved, string? comment, CancellationToken ct = default, string? clientIp = null) =>
            Task.FromResult(false);

        public bool CancelRoomRun(Guid roomId) => false;
    }

    /// <summary>An unlisted room whose heartbeat the UI turned on, exactly as the settings form leaves it.</summary>
    private static async Task<(AsterlyDbContext Db, SqliteConnection Connection, ChatRoom Room)> SeedRoomWithHeartbeatOverrideAsync()
    {
        var (db, conn) = await CreateSqliteDbAsync();
        var room = await SeedRoomAsync(db, CreateDefaultEndpoint(), 1);
        db.ChatMessages.Add(new ChatMessage
        {
            Id = Guid.NewGuid(),
            ChatRoomId = room.Id,
            Role = "assistant",
            SenderName = "BotA",
            Content = "working",
            CreatedAt = AutomationNow.AddMinutes(-45),
        });
        await db.SaveChangesAsync();

        // heartbeat on with no interval: what the UI sends for a room appsettings never listed (0 means "unset").
        await RoomAutomationOverride.SaveAsync(db, room.Id, new RoomAutomationOverride(true, 0, false, 0), CancellationToken.None);
        return (db, conn, room);
    }

    private static RoomAutomationService CreateService(
        AsterlyDbContext db, IConfiguration configuration, TimeProvider time, IGroupChatOrchestrator orchestrator)
    {
        var connection = db.Database.GetDbConnection();
        var services = new ServiceCollection();
        services.AddScoped(_ => new AsterlyDbContext(
            new DbContextOptionsBuilder<AsterlyDbContext>().UseSqlite(connection).Options));
        services.AddSingleton(orchestrator);
        var provider = services.BuildServiceProvider();

        return new RoomAutomationService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            new InMemoryRunRegistry(),
            new LlmOutageRegistry(),
            configuration,
            NullLogger<RoomAutomationService>.Instance,
            time);
    }

    [Fact]
    public async Task DefaultInstallWithNoConfiguredRooms_TicksTheRoomTheUiTurnedOn()
    {
        var (db, connection, room) = await SeedRoomWithHeartbeatOverrideAsync();
        await using var _ = connection;
        await using var __ = db;

        var turn = new TaskCompletionSource<(Guid, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var time = new FastTickTimeProvider();
        var service = CreateService(db, new ConfigurationBuilder().Build(), time, new RecordingAutomationOrchestrator(turn));
        using var ___ = service;

        await ((IHostedService)service).StartAsync(CancellationToken.None);
        var (tickedRoomId, message) = await turn.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(room.Id, tickedRoomId);
        Assert.StartsWith(RoomAutomation.HeartbeatPrefix, message, StringComparison.Ordinal);
        await ((IHostedService)service).StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task ExplicitMasterSwitchOff_KeepsTheLoopStoppedEvenWithAnOverride()
    {
        var (db, connection, _) = await SeedRoomWithHeartbeatOverrideAsync();
        await using var _ = connection;
        await using var __ = db;

        var turn = new TaskCompletionSource<(Guid, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var time = new FastTickTimeProvider();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Automation:Enabled"] = "false" })
            .Build();
        var service = CreateService(db, configuration, time, new RecordingAutomationOrchestrator(turn));
        using var ___ = service;

        await ((IHostedService)service).StartAsync(CancellationToken.None);
        // StopAsync waits for ExecuteAsync to finish, so this joins the loop instead of racing it: the documented
        // off switch must return before the loop arms its timer, no sleeping and no timing assumption.
        await ((IHostedService)service).StopAsync(CancellationToken.None);

        Assert.False(turn.Task.IsCompleted);
        Assert.False(time.TimerArmed);
    }
}
