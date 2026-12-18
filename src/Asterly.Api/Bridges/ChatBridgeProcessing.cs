using Asterly.Api.Orchestration;
using System.Collections.Concurrent;
using Asterly.Api.Data;
using Asterly.Api.Plugins;

namespace Asterly.Api.Bridges;

public interface IChatBridgeConfigStore
{
    Task<ChatBridgeConfig> GetAsync(CancellationToken ct);
    Task<ChatBridgeConfig> PatchAsync(Func<ChatBridgeConfig, ChatBridgeConfig> patch, CancellationToken ct);
}

public interface IChatBridgeRoomReader
{
    Task<string> GetStatusAsync(Guid? roomId, bool isRunning, CancellationToken ct);
    Task<Guid?> FindRoomAsync(string name, CancellationToken ct);
}

public interface IChatBridgeAudit
{
    Task RecordAsync(string action, Guid? roomId, long chatId, bool refused, CancellationToken ct);
}

public sealed class ChatBridgeRunManager(
    IServiceScopeFactory scopeFactory,
    IChatBridgeProvider provider,
    ILogger<ChatBridgeRunManager> logger) : IAsyncDisposable
{
    private sealed class ActiveRun(CancellationTokenSource cancellation)
    {
        public CancellationTokenSource Cancellation { get; } = cancellation;
        public Task Task { get; set; } = Task.CompletedTask;
    }

    private readonly ConcurrentDictionary<Guid, ActiveRun> _active = new();
    private readonly Lock _stateLock = new();
    private bool _disposed;

    public bool IsRunning(Guid roomId) => _active.ContainsKey(roomId);

    public bool TryStart(Guid roomId, long chatId, string text, CancellationToken shutdownToken,
        Func<CancellationToken, Task> recordAudit)
    {
        lock (_stateLock)
        {
            if (_disposed)
            {
                return false;
            }

            var cancellation = CancellationTokenSource.CreateLinkedTokenSource(shutdownToken);
            var run = new ActiveRun(cancellation);
            if (!_active.TryAdd(roomId, run))
            {
                cancellation.Dispose();
                return false;
            }

            run.Task = Task.Run(() => ExecuteAsync(roomId, chatId, text, run, recordAudit), CancellationToken.None);
            return true;
        }
    }

    public async Task<bool> StopAsync(Guid roomId, CancellationToken ct)
    {
        var tracked = _active.TryGetValue(roomId, out var run);
        if (tracked)
        {
            try
            {
                run!.Cancellation.Cancel();
            }
            catch (ObjectDisposedException)
            {
                tracked = false;
            }
        }

        await using var scope = scopeFactory.CreateAsyncScope();
        var orchestrator = scope.ServiceProvider.GetRequiredService<IGroupChatOrchestrator>();
        return orchestrator.CancelRoomRun(roomId) || tracked;
    }

    private async Task ExecuteAsync(Guid roomId, long chatId, string text, ActiveRun run,
        Func<CancellationToken, Task> recordAudit)
    {
        try
        {
            await recordAudit(run.Cancellation.Token);
            await using var scope = scopeFactory.CreateAsyncScope();
            var orchestrator = scope.ServiceProvider.GetRequiredService<IGroupChatOrchestrator>();
            await ChatBridgeService.RunTurnAsync(
                orchestrator, provider, roomId, chatId, text, run.Cancellation.Token);
        }
        catch (OperationCanceledException) when (run.Cancellation.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            logger.LogWarning("Telegram bridge room task failed ({ExceptionType}).", ex.GetType().Name);
            try
            {
                await provider.SendTextAsync(chatId, "The room could not complete the request.", CancellationToken.None);
            }
            catch (Exception sendException)
            {
                logger.LogWarning("Telegram bridge notification failed ({ExceptionType}).", sendException.GetType().Name);
            }
        }
        finally
        {
            _active.TryRemove(new KeyValuePair<Guid, ActiveRun>(roomId, run));
            run.Cancellation.Dispose();
        }
    }

    public async ValueTask DisposeAsync()
    {
        ActiveRun[] runs;
        lock (_stateLock)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            runs = _active.Values.ToArray();
        }

        foreach (var run in runs)
        {
            try
            {
                run.Cancellation.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
        await Task.WhenAll(runs.Select(run => run.Task));
    }
}

public sealed class ChatBridgeMessageProcessor(
    IChatBridgeConfigStore configStore,
    IChatBridgeProvider provider,
    ChatBridgeRunManager runs,
    IChatBridgeRoomReader roomReader,
    ILogger<ChatBridgeMessageProcessor> logger,
    IChatBridgeAudit audit)
{
    private readonly ConcurrentDictionary<long, byte> _ignoredChatsLogged = new();

    public async Task ProcessAsync(ChatBridgeUpdate update, CancellationToken ct)
    {
        if (update.ChatType != "private" || update.ChatId <= 0 || string.IsNullOrWhiteSpace(update.Text))
        {
            return;
        }

        var config = await configStore.GetAsync(ct);
        if (provider is TelegramChatBridgeProvider telegram &&
            SecretProtector.Readable(config.BotToken) is { Length: > 0 } token)
        {
            telegram.SetBotToken(token);
        }

        var command = ChatBridgeCommands.Parse(update.Text);
        if (command.Kind == ChatBridgeCommandKind.Pair)
        {
            await ProcessPairAsync(config, update.ChatId, command.Argument, ct);
            return;
        }

        if (!config.Enabled || !config.IsChatAllowed(update.ChatId))
        {
            if (config.Enabled && _ignoredChatsLogged.TryAdd(update.ChatId, 0))
            {
                logger.LogInformation("Ignored a chat bridge message from a chat that is not allowlisted.");
            }
            if (config.Enabled && update.Text.TrimStart().StartsWith('/'))
            {
                await audit.RecordAsync("command", config.BoundRoomId, update.ChatId, true, ct);
            }
            return;
        }

        switch (command.Kind)
        {
            case ChatBridgeCommandKind.Status:
                await SendAsync(update.ChatId,
                    await roomReader.GetStatusAsync(config.BoundRoomId,
                        config.BoundRoomId is { } id && runs.IsRunning(id), ct), ct);
                break;
            case ChatBridgeCommandKind.Stop:
                await audit.RecordAsync("stop", config.BoundRoomId, update.ChatId, false, ct);
                if (config.BoundRoomId is not { } roomId)
                {
                    await SendAsync(update.ChatId, "No room is bound.", ct);
                    break;
                }
                await SendAsync(update.ChatId,
                    await runs.StopAsync(roomId, ct) ? "Run stopped." : "No active run.", ct);
                break;
            case ChatBridgeCommandKind.Room:
                await SwitchRoomAsync(update.ChatId, command.Argument, ct);
                break;
            case ChatBridgeCommandKind.Unsupported:
                await SendAsync(update.ChatId, "Unsupported command.", ct);
                break;
            case ChatBridgeCommandKind.Text:
                if (!config.WriteEnabled)
                {
                    await SendAsync(update.ChatId, "Room runs are disabled for Telegram.", ct);
                    break;
                }
                if (config.BoundRoomId is not { } boundRoomId)
                {
                    await SendAsync(update.ChatId, "No room is bound.", ct);
                    break;
                }
                if (!runs.TryStart(boundRoomId, update.ChatId, update.Text, ct,
                        runCt => audit.RecordAsync("run", boundRoomId, update.ChatId, false, runCt)))
                {
                    await SendAsync(update.ChatId, "Room busy: a run is already in progress.", ct);
                }
                break;
        }
    }

    private async Task ProcessPairAsync(ChatBridgeConfig config, long chatId, string? code, CancellationToken ct)
    {
        if (!config.Enabled || string.IsNullOrWhiteSpace(config.PairingCodeHash) ||
            config.PairingExpiresAt is not { } expiry || expiry <= DateTimeOffset.UtcNow)
        {
            await audit.RecordAsync("pair", config.BoundRoomId, chatId, true, ct);
            await SendAsync(chatId, "Pairing code is invalid or expired.", ct);
            return;
        }

        var pairing = new ChatBridgePairing(config.PairingCodeHash, expiry);
        if (pairing.TryMatch(code ?? string.Empty, DateTimeOffset.UtcNow))
        {
            var paired = false;
            await configStore.PatchAsync(current =>
            {
                if (!current.Enabled || current.PairingCodeHash != config.PairingCodeHash ||
                    current.PairingExpiresAt is not { } currentExpiry ||
                    currentExpiry <= DateTimeOffset.UtcNow)
                {
                    return current;
                }

                paired = true;
                return current with
                {
                    AllowedChatIds = current.AllowedChatIds.Append(chatId).Distinct().ToArray(),
                    PairingCodeHash = null,
                    PairingExpiresAt = null,
                    PairingAttempts = 0,
                };
            }, ct);
            await audit.RecordAsync("pair", config.BoundRoomId, chatId, !paired, ct);
            await SendAsync(chatId, paired ? "Pairing complete." : "Pairing code is invalid or expired.", ct);
            return;
        }

        var invalidated = false;
        await configStore.PatchAsync(current =>
        {
            if (current.PairingCodeHash != config.PairingCodeHash)
            {
                return current;
            }

            var attempts = current.PairingAttempts + 1;
            invalidated = attempts >= ChatBridgePairing.MaxFailedAttempts;
            return invalidated
                ? current with { PairingCodeHash = null, PairingExpiresAt = null, PairingAttempts = 0 }
                : current with { PairingAttempts = attempts };
        }, ct);
        await audit.RecordAsync("pair", config.BoundRoomId, chatId, true, ct);
        await SendAsync(chatId,
            invalidated ? "Pairing code is invalid; create a new code." : "Pairing code is invalid or expired.", ct);
    }

    private async Task SwitchRoomAsync(long chatId, string? roomName, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(roomName))
        {
            await SendAsync(chatId, "Usage: /room <name>", ct);
            return;
        }

        var roomId = await roomReader.FindRoomAsync(roomName, ct);
        if (roomId is null)
        {
            await audit.RecordAsync("room", null, chatId, true, ct);
            await SendAsync(chatId, "Room not found or not allowed.", ct);
            return;
        }

        var switched = false;
        await configStore.PatchAsync(current =>
        {
            if (!current.Enabled || !current.IsChatAllowed(chatId) ||
                current.AllowedRoomIds is not { Count: > 0 } allowed ||
                (current.BoundRoomId != roomId && !allowed.Contains(roomId.Value)))
            {
                return current;
            }

            switched = true;
            return current with { BoundRoomId = roomId };
        }, ct);
        await audit.RecordAsync("room", roomId, chatId, !switched, ct);
        await SendAsync(chatId, switched ? "Room switched." : "Room not found or not allowed.", ct);
    }

    private async Task SendAsync(long chatId, string text, CancellationToken ct)
    {
        foreach (var part in ChatBridgeText.Split(SecretRedactor.Redact(text), ChatBridgeText.TelegramLimit))
        {
            await provider.SendTextAsync(chatId, part, ct);
        }
    }
}
