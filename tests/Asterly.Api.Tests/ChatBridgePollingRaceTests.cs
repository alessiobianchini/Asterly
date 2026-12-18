using System.Reflection;
using System.Text.Json;
using Asterly.Api.Bridges;
using Asterly.Api.Data;
using Asterly.Api.Orchestration;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Asterly.Api.Tests;

public sealed class ChatBridgePollingRaceTests
{
    [Fact]
    public async Task StaleTextIsNotRunButItsOffsetIsPersisted()
    {
        var roomId = Guid.NewGuid();
        await using var scenario = await BridgeScenario.StartAsync(
            new ChatBridgeConfig(true, [42], roomId, "token", WriteEnabled: true));

        scenario.Provider.ReturnUpdate(new ChatBridgeUpdate(101, 42, "old request", DateTimeOffset.UtcNow.AddMinutes(-6), "private"));
        await scenario.Provider.SecondPollStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.False(scenario.IsRunning(roomId));
        Assert.Equal(101, (await scenario.ReadSettingsAsync()).LastConfirmedUpdateId);
    }

    [Fact]
    public async Task TextWithoutMessageDateIsNotRunButIsConfirmed()
    {
        var roomId = Guid.NewGuid();
        await using var scenario = await BridgeScenario.StartAsync(
            new ChatBridgeConfig(true, [42], roomId, "token", WriteEnabled: true));

        scenario.Provider.ReturnUpdate(new ChatBridgeUpdate(100, 42, "undated request", ChatType: "private"));
        await scenario.Provider.SecondPollStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.False(scenario.IsRunning(roomId));
        Assert.Equal(100, (await scenario.ReadSettingsAsync()).LastConfirmedUpdateId);
    }

    [Fact]
    public async Task FreshTextRunsAndOffsetSurvivesServiceRestart()
    {
        var roomId = Guid.NewGuid();
        ChatBridgeConfig saved;
        await using (var scenario = await BridgeScenario.StartAsync(
            new ChatBridgeConfig(true, [42], roomId, "token", WriteEnabled: true)))
        {
            scenario.Provider.ReturnUpdate(new ChatBridgeUpdate(102, 42, "fresh request", DateTimeOffset.UtcNow, "private"));
            await scenario.Provider.SecondPollStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));
            await scenario.Orchestrator.Started.Task.WaitAsync(TimeSpan.FromSeconds(30));
            saved = await scenario.ReadSettingsAsync();
            Assert.Equal(102, saved.LastConfirmedUpdateId);
        }

        await using var restarted = await BridgeScenario.StartAsync(saved);
        Assert.Equal(103, restarted.Provider.FirstOffset);
    }

    [Fact]
    public async Task TokenChangedDuringPollDoesNotRunOrConfirmOldBotsUpdates()
    {
        var roomId = Guid.NewGuid();
        var initial = new ChatBridgeConfig(true, [42], roomId, "old-token", WriteEnabled: true);
        await using var scenario = await BridgeScenario.StartAsync(initial);
        await scenario.UpdateSettingsAsync(initial with { BotToken = "new-token", LastConfirmedUpdateId = 0 });

        scenario.Provider.ReturnUpdate(new ChatBridgeUpdate(55, 42, "old bot request", DateTimeOffset.UtcNow, "private"));
        await scenario.Provider.SecondPollStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.False(scenario.IsRunning(roomId));
        Assert.Equal(0, (await scenario.ReadSettingsAsync()).LastConfirmedUpdateId);
    }

    [Fact]
    public async Task GroupUpdateIsConfirmedWithoutRunning()
    {
        var roomId = Guid.NewGuid();
        await using var scenario = await BridgeScenario.StartAsync(
            new ChatBridgeConfig(true, [42], roomId, "token", WriteEnabled: true));

        scenario.Provider.ReturnUpdate(new ChatBridgeUpdate(77, 42, "request", DateTimeOffset.UtcNow, "group"));
        await scenario.Provider.SecondPollStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.False(scenario.IsRunning(roomId));
        Assert.Equal(77, (await scenario.ReadSettingsAsync()).LastConfirmedUpdateId);
    }

    [Fact]
    public async Task ChatRemovedFromAllowlistDuringLongPollIsNotProcessed()
    {
        var initial = new ChatBridgeConfig(true, [42], Guid.NewGuid(), "old-token");
        await using var scenario = await BridgeScenario.StartAsync(initial);

        await scenario.Provider.FirstPollStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await scenario.UpdateSettingsAsync(initial with { AllowedChatIds = [73] });
        scenario.Provider.ReturnUpdate(new ChatBridgeUpdate(1, 42, "start a room run", DateTimeOffset.UtcNow, "private"));
        await scenario.Provider.SecondPollStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(0, scenario.Orchestrator.RunCount);
    }

    [Fact]
    public async Task PairingAfterAllowlistChangePreservesCurrentSettings()
    {
        var pairing = ChatBridgePairing.Create("PAIR-CODE", DateTimeOffset.UtcNow, TimeSpan.FromMinutes(10));
        var initial = new ChatBridgeConfig(
            true, [42], Guid.NewGuid(), "old-token", pairing.CodeHash, pairing.ExpiresAt);
        await using var scenario = await BridgeScenario.StartAsync(initial);

        await scenario.Provider.FirstPollStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await scenario.UpdateSettingsAsync(initial with { AllowedChatIds = [73] });
        scenario.Provider.ReturnUpdate(new ChatBridgeUpdate(1, 99, "/pair PAIR-CODE", DateTimeOffset.UtcNow, "private"));
        await scenario.Provider.SecondPollStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var saved = await scenario.ReadSettingsAsync();
        Assert.Equal([73L, 99L], saved.AllowedChatIds);
        Assert.Equal("old-token", saved.BotToken);
        Assert.True(saved.Enabled);
    }

    [Fact]
    public async Task PairingAfterBridgeIsDisabledDoesNotRestoreEnabledOrReplaceSettings()
    {
        var pairing = ChatBridgePairing.Create("PAIR-CODE", DateTimeOffset.UtcNow, TimeSpan.FromMinutes(10));
        var initial = new ChatBridgeConfig(
            true, [42], Guid.NewGuid(), "old-token", pairing.CodeHash, pairing.ExpiresAt);
        await using var scenario = await BridgeScenario.StartAsync(initial);

        await scenario.Provider.FirstPollStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await scenario.UpdateSettingsAsync(initial with
        {
            Enabled = false,
            AllowedChatIds = [73],
        });
        scenario.Provider.ReturnUpdate(new ChatBridgeUpdate(1, 99, "/pair PAIR-CODE", DateTimeOffset.UtcNow, "private"));
        await scenario.Provider.FirstMessageSent.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var saved = await scenario.ReadSettingsAsync();
        Assert.False(saved.Enabled);
        Assert.Equal([73L], saved.AllowedChatIds);
        Assert.Equal("old-token", saved.BotToken);
        Assert.DoesNotContain(99L, saved.AllowedChatIds);
    }

    private sealed class BridgeScenario : IAsyncDisposable
    {
        private readonly ServiceProvider _services;
        private readonly SqliteConnection _connection;
        private readonly SecretProtector _protector;
        private readonly IHostedService _hostedService;
        private readonly ConfigStoreDispatchProxy? _configStore;
        private readonly IAsyncDisposable? _runManager;

        private BridgeScenario(
            ServiceProvider services,
            SqliteConnection connection,
            SecretProtector protector,
            IHostedService hostedService,
            PollGateProvider provider,
            RecordingOrchestrator orchestrator,
            ConfigStoreDispatchProxy? configStore,
            IAsyncDisposable? runManager)
        {
            _services = services;
            _connection = connection;
            _protector = protector;
            _hostedService = hostedService;
            Provider = provider;
            Orchestrator = orchestrator;
            _configStore = configStore;
            _runManager = runManager;
        }

        public PollGateProvider Provider { get; }
        public RecordingOrchestrator Orchestrator { get; }
        public bool IsRunning(Guid roomId) => ((ChatBridgeRunManager)_runManager!).IsRunning(roomId);

        public static async Task<BridgeScenario> StartAsync(ChatBridgeConfig initial)
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var protector = new SecretProtector(new EphemeralDataProtectionProvider());
            var provider = new PollGateProvider();
            var orchestrator = new RecordingOrchestrator();
            var services = new ServiceCollection()
                .AddLogging()
                .AddDbContext<AsterlyDbContext>(options => options.UseSqlite(connection))
                .AddScoped<IGroupChatOrchestrator>(_ => orchestrator)
                .BuildServiceProvider();

            try
            {
                await SaveSettingsAsync(services, protector, initial);
                var assembly = typeof(ChatBridgeService).Assembly;
                var currentProcessorType = assembly.GetType("Asterly.Api.Bridges.ChatBridgeMessageProcessor");
                ConfigStoreDispatchProxy? configStore = null;
                object service;
                IAsyncDisposable? runManager = null;
                if (currentProcessorType is null)
                {
                    service = ActivatorUtilities.CreateInstance<ChatBridgeService>(services, provider, protector);
                }
                else
                {
                    var configStoreInterface = assembly.GetType("Asterly.Api.Bridges.IChatBridgeConfigStore")!;
                    var storeProxy = (ConfigStoreDispatchProxy)DispatchProxy.Create(
                        configStoreInterface, typeof(ConfigStoreDispatchProxy));
                    storeProxy.Current = initial;
                    configStore = storeProxy;

                    var roomReaderInterface = assembly.GetType("Asterly.Api.Bridges.IChatBridgeRoomReader")!;
                    var roomReader = DispatchProxy.Create(roomReaderInterface, typeof(RoomReaderDispatchProxy));
                    var runManagerType = assembly.GetType("Asterly.Api.Bridges.ChatBridgeRunManager")!;
                    var runManagerObject = Activator.CreateInstance(runManagerType,
                        services.GetRequiredService<IServiceScopeFactory>(),
                        provider,
                        NullLoggerFor(runManagerType))!;
                    runManager = (IAsyncDisposable)runManagerObject;

                    var processor = Activator.CreateInstance(currentProcessorType,
                        storeProxy,
                        provider,
                        runManagerObject,
                        roomReader,
                        NullLoggerFor(currentProcessorType),
                        new ChatBridgeAudit(services.GetRequiredService<IServiceScopeFactory>()))!;
                    var forwarderType = assembly.GetType("Asterly.Api.Bridges.ChatBridgeNotificationForwarder")!;
                    var forwarder = Activator.CreateInstance(forwarderType,
                        storeProxy,
                        provider,
                        NullLoggerFor(forwarderType))!;
                    var notificationFeed = Activator.CreateInstance(
                        assembly.GetType("Asterly.Api.Orchestration.RunNotificationFeed")!)!;
                    service = Activator.CreateInstance(typeof(ChatBridgeService),
                        storeProxy,
                        provider,
                        processor,
                        forwarder,
                        notificationFeed,
                        NullLoggerFor(typeof(ChatBridgeService)),
                        TimeProvider.System)!;
                }

                var hostedService = (IHostedService)service;
                await hostedService.StartAsync(CancellationToken.None);
                await provider.FirstPollStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                return new BridgeScenario(
                    services, connection, protector, hostedService, provider, orchestrator, configStore, runManager);
            }
            catch
            {
                await services.DisposeAsync();
                await connection.DisposeAsync();
                throw;
            }
        }

        public async Task UpdateSettingsAsync(ChatBridgeConfig updated)
        {
            if (_configStore is not null)
            {
                _configStore.Current = updated;
                return;
            }

            await SaveSettingsAsync(_services, _protector, updated);
        }

        public async Task<ChatBridgeConfig> ReadSettingsAsync()
        {
            if (_configStore is not null)
            {
                return _configStore.Current;
            }

            await using var scope = _services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
            var stored = await db.AppSettings
                .Where(setting => setting.Key == ChatBridgeService.SettingsKey)
                .Select(setting => setting.Value)
                .SingleAsync();
            return JsonSerializer.Deserialize<ChatBridgeConfig>(_protector.UnprotectConfigJson(stored))!;
        }

        public async ValueTask DisposeAsync()
        {
            await _hostedService.StopAsync(CancellationToken.None);
            if (_runManager is not null)
            {
                await _runManager.DisposeAsync();
            }
            await _services.DisposeAsync();
            await _connection.DisposeAsync();
        }

        private static async Task SaveSettingsAsync(
            ServiceProvider services,
            SecretProtector protector,
            ChatBridgeConfig config)
        {
            await using var scope = services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
            await db.Database.EnsureCreatedAsync();
            var row = await db.AppSettings.FirstOrDefaultAsync(
                setting => setting.Key == ChatBridgeService.SettingsKey);
            if (row is null)
            {
                row = new AppSetting { Key = ChatBridgeService.SettingsKey };
                db.AppSettings.Add(row);
            }
            row.Value = protector.ProtectConfigJson(JsonSerializer.Serialize(config));
            await db.SaveChangesAsync();
        }

        private static object NullLoggerFor(Type categoryType) =>
            typeof(NullLogger<>).MakeGenericType(categoryType)
                .GetField("Instance", BindingFlags.Public | BindingFlags.Static)!
                .GetValue(null)!;
    }

    private sealed class PollGateProvider : IChatBridgeProvider
    {
        private readonly TaskCompletionSource<ChatBridgeUpdate> _nextUpdate =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _pollCount;

        public TaskCompletionSource FirstPollStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SecondPollStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource FirstMessageSent { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public long FirstOffset { get; private set; }

        public Task<IReadOnlyList<ChatBridgeUpdate>> GetUpdatesAsync(long offset, CancellationToken ct)
        {
            var poll = Interlocked.Increment(ref _pollCount);
            if (poll == 1)
            {
                FirstOffset = offset;
                FirstPollStarted.TrySetResult();
                return FirstPollAsync(ct);
            }

            SecondPollStarted.TrySetResult();
            return WaitForStopAsync(ct);
        }

        public void ReturnUpdate(ChatBridgeUpdate update) => _nextUpdate.TrySetResult(update);

        public Task SendTextAsync(long chatId, string text, CancellationToken ct)
        {
            FirstMessageSent.TrySetResult();
            return Task.CompletedTask;
        }

        private async Task<IReadOnlyList<ChatBridgeUpdate>> FirstPollAsync(CancellationToken ct) =>
            [await _nextUpdate.Task.WaitAsync(ct)];

        private static async Task<IReadOnlyList<ChatBridgeUpdate>> WaitForStopAsync(CancellationToken ct)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return [];
        }
    }

    private sealed class RecordingOrchestrator : IGroupChatOrchestrator
    {
        private int _runCount;
        public int RunCount => Volatile.Read(ref _runCount);
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async IAsyncEnumerable<OrchestratorEvent> RunRoomTurnAsync(
            Guid roomId,
            string userMessage,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default,
            bool replaceActiveRun = false,
            string senderName = "User")
        {
            Interlocked.Increment(ref _runCount);
            Started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            yield return new BotMessageEndEvent(
                roomId, Guid.NewGuid(), Guid.NewGuid(), "test bot", "completed",
                null, null, DateTimeOffset.UtcNow);
            await Task.CompletedTask;
        }

        public Task<bool> ResolveApprovalAsync(
            Guid approvalId,
            bool approved,
            string? comment,
            CancellationToken ct = default,
            string? clientIp = null) => Task.FromResult(false);

        public bool CancelRoomRun(Guid roomId) => false;
    }
}

public class ConfigStoreDispatchProxy : DispatchProxy
{
    public ChatBridgeConfig Current { get; set; } = null!;

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod?.Name == "GetAsync")
        {
            return Task.FromResult(Current);
        }
        if (targetMethod?.Name == "PatchAsync")
        {
            Current = ((Func<ChatBridgeConfig, ChatBridgeConfig>)args![0]!)(Current);
            return Task.FromResult(Current);
        }

        throw new NotSupportedException($"Unsupported config-store call: {targetMethod?.Name}");
    }
}

public class RoomReaderDispatchProxy : DispatchProxy
{
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
        targetMethod?.Name switch
        {
            "GetStatusAsync" => Task.FromResult("Room: test; run active: no; last bot: none"),
            "FindRoomAsync" => Task.FromResult<Guid?>(null),
            _ => throw new NotSupportedException($"Unsupported room-reader call: {targetMethod?.Name}"),
        };
}
