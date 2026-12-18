using System.Collections.Concurrent;
using System.Text.Json;
using Asterly.Api.Data;
using Asterly.Api.Orchestration;
using Microsoft.EntityFrameworkCore;

namespace Asterly.Api.Bridges;

public sealed class ChatBridgeService(
    IServiceScopeFactory scopeFactory,
    IChatBridgeProvider provider,
    SecretProtector secretProtector,
    ILogger<ChatBridgeService> logger,
    TimeProvider? timeProvider = null) : BackgroundService
{
    public const string SettingsKey = "chat_bridge_telegram";
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly ConcurrentDictionary<long, byte> _ignoredChatsLogged = new();
    private long _offset;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var delayMs = 1000;
        var outageLogged = false;
        while (!stoppingToken.IsCancellationRequested)
        {
            ChatBridgeConfig? config = null;
            try
            {
                config = await LoadConfigAsync(stoppingToken);
                if (!config.Enabled || string.IsNullOrWhiteSpace(config.BotToken))
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), _time, stoppingToken);
                    delayMs = 1000;
                    continue;
                }

                if (provider is TelegramChatBridgeProvider telegram)
                {
                    telegram.SetBotToken(config.BotToken);
                }

                var updates = await provider.GetUpdatesAsync(_offset == 0 ? 0 : _offset + 1, stoppingToken);
                foreach (var update in updates.OrderBy(update => update.UpdateId))
                {
                    _offset = Math.Max(_offset, update.UpdateId);
                    await ProcessUpdateAsync(config, update, stoppingToken);
                }

                if (outageLogged)
                {
                    logger.LogInformation("Telegram chat bridge recovered.");
                    outageLogged = false;
                }
                delayMs = 1000;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                if (!outageLogged)
                {
                    logger.LogWarning("Telegram chat bridge provider is unreachable or failed.");
                    outageLogged = true;
                }
                logger.LogDebug(ex, "Telegram chat bridge poll failure.");
                delayMs = Math.Min(delayMs * 2, 30000);
            }

            await Task.Delay(TimeSpan.FromMilliseconds(delayMs), _time, stoppingToken);
        }
    }

    private async Task<ChatBridgeConfig> LoadConfigAsync(CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
        var row = await db.AppSettings.AsNoTracking().FirstOrDefaultAsync(setting => setting.Key == SettingsKey, ct);
        if (row is null)
        {
            return new ChatBridgeConfig(false, [], null);
        }

        var readableJson = secretProtector.UnprotectConfigJson(row.Value);
        try
        {
            return JsonSerializer.Deserialize<ChatBridgeConfig>(readableJson,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                ?? new ChatBridgeConfig(false, [], null);
        }
        catch (JsonException)
        {
            logger.LogWarning("Telegram chat bridge settings are invalid; the bridge stays disabled.");
            return new ChatBridgeConfig(false, [], null);
        }
    }

    private async Task ProcessUpdateAsync(ChatBridgeConfig config, ChatBridgeUpdate update, CancellationToken ct)
    {
        var command = ChatBridgeCommands.Parse(update.Text);
        if (command.Kind == ChatBridgeCommandKind.Pair)
        {
            await ProcessPairAsync(config, update.ChatId, command.Argument, ct);
            return;
        }

        if (!config.IsChatAllowed(update.ChatId))
        {
            if (_ignoredChatsLogged.TryAdd(update.ChatId, 0))
            {
                logger.LogInformation("Ignored a chat bridge message from a chat that is not allowlisted.");
            }
            return;
        }

        switch (command.Kind)
        {
            case ChatBridgeCommandKind.Status:
                await SendStatusAsync(update.ChatId, config.BoundRoomId, ct);
                break;
            case ChatBridgeCommandKind.Stop:
                await StopRunAsync(update.ChatId, config.BoundRoomId, ct);
                break;
            case ChatBridgeCommandKind.Room:
                await SwitchRoomAsync(update.ChatId, command.Argument, ct);
                break;
            case ChatBridgeCommandKind.Unsupported:
                await SendAsync(update.ChatId, "Unsupported command.", ct);
                break;
            case ChatBridgeCommandKind.Text:
                await SendPlainTextAsync(update.ChatId, config, update.Text, ct);
                break;
        }
    }

    private async Task ProcessPairAsync(ChatBridgeConfig config, long chatId, string? code, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(config.PairingCodeHash) || config.PairingExpiresAt is not { } expires)
        {
            await SendAsync(chatId, "Pairing is not configured.", ct);
            return;
        }

        var pairing = new ChatBridgePairing(config.PairingCodeHash, expires);
        if (!pairing.TryMatch(code ?? string.Empty, _time.GetUtcNow()))
        {
            await SendAsync(chatId, "Pairing code is invalid or expired.", ct);
            return;
        }

        var allowed = config.AllowedChatIds.Append(chatId).Distinct().ToArray();
        await SaveConfigAsync(config with
        {
            AllowedChatIds = allowed,
            PairingCodeHash = null,
            PairingExpiresAt = null,
        }, ct);
        await SendAsync(chatId, "Pairing complete.", ct);
    }

    private async Task SendStatusAsync(long chatId, Guid? roomId, CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
        var registry = scope.ServiceProvider.GetRequiredService<InMemoryRunRegistry>();
        var room = roomId is { } id
            ? await db.ChatRooms.AsNoTracking().FirstOrDefaultAsync(candidate => candidate.Id == id, ct)
            : null;
        var active = roomId is { } roomIdValue && registry.IsRunActive(roomIdValue);
        var lastBot = roomId is { } currentRoomId
            ? await db.ChatMessages.AsNoTracking()
                .Where(message => message.ChatRoomId == currentRoomId && message.Role == "assistant")
                .OrderByDescending(message => message.CreatedAt)
                .Select(message => message.SenderName)
                .FirstOrDefaultAsync(ct)
            : null;
        await SendAsync(chatId,
            $"Room: {room?.Name ?? "not bound"}; run active: {(active ? "yes" : "no")}; last bot: {lastBot ?? "none"}",
            ct);
    }

    private async Task StopRunAsync(long chatId, Guid? roomId, CancellationToken ct)
    {
        if (roomId is not { } id)
        {
            await SendAsync(chatId, "No room is bound.", ct);
            return;
        }

        await using var scope = scopeFactory.CreateAsyncScope();
        var orchestrator = scope.ServiceProvider.GetRequiredService<IGroupChatOrchestrator>();
        await SendAsync(chatId, orchestrator.CancelRoomRun(id) ? "Run stopped." : "No active run.", ct);
    }

    private async Task SwitchRoomAsync(long chatId, string? roomName, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(roomName))
        {
            await SendAsync(chatId, "Usage: /room <name>", ct);
            return;
        }

        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
        var room = await db.ChatRooms.AsNoTracking()
            .FirstOrDefaultAsync(candidate =>
                !candidate.IsDirect && !candidate.IsArchived &&
                candidate.Name.ToLower() == roomName.ToLower(), ct);
        if (room is null)
        {
            await SendAsync(chatId, "Room not found or not allowed.", ct);
            return;
        }

        var config = await LoadConfigAsync(ct);
        await SaveConfigAsync(config with { BoundRoomId = room.Id }, ct);
        await SendAsync(chatId, $"Room switched to {room.Name}.", ct);
    }

    private async Task SendPlainTextAsync(long chatId, ChatBridgeConfig config, string text, CancellationToken ct)
    {
        if (config.BoundRoomId is not { } roomId)
        {
            await SendAsync(chatId, "No room is bound.", ct);
            return;
        }

        await using var scope = scopeFactory.CreateAsyncScope();
        var orchestrator = scope.ServiceProvider.GetRequiredService<IGroupChatOrchestrator>();
        await RunTurnAsync(orchestrator, provider, roomId, chatId, text, ct);
    }

    public static async Task RunTurnAsync(
        IGroupChatOrchestrator orchestrator,
        IChatBridgeProvider provider,
        Guid roomId,
        long chatId,
        string text,
        CancellationToken ct)
    {
        var busy = false;
        var sentFinal = false;
        await foreach (var eventItem in orchestrator.RunRoomTurnAsync(roomId, text, ct, false, "Telegram").WithCancellation(ct))
        {
            if (eventItem is RoomBusyEvent)
            {
                busy = true;
            }
            else if (eventItem is BotMessageEndEvent botEnd)
            {
                sentFinal = true;
                foreach (var part in ChatBridgeText.Split(
                    Asterly.Api.Plugins.SecretRedactor.Redact(botEnd.Content),
                    ChatBridgeText.TelegramLimit))
                {
                    await provider.SendTextAsync(chatId, part, ct);
                }
            }
            else if (eventItem is RunErrorEvent)
            {
                await provider.SendTextAsync(chatId, "The room could not complete the request.", ct);
            }
        }

        if (busy)
        {
            await provider.SendTextAsync(chatId, "Room busy: a run is already in progress.", ct);
        }
        else if (!sentFinal)
        {
            await provider.SendTextAsync(chatId, "The room completed without a final message.", ct);
        }
    }

    private async Task SendAsync(long chatId, string text, CancellationToken ct)
    {
        foreach (var part in ChatBridgeText.Split(SecretProtectorText.Redact(text), ChatBridgeText.TelegramLimit))
        {
            await provider.SendTextAsync(chatId, part, ct);
        }
    }

    private async Task SaveConfigAsync(ChatBridgeConfig config, CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
        var row = await db.AppSettings.FirstOrDefaultAsync(setting => setting.Key == SettingsKey, ct);
        if (row is null)
        {
            row = new AppSetting { Key = SettingsKey };
            db.AppSettings.Add(row);
        }

        var plainJson = JsonSerializer.Serialize(config);
        row.Value = secretProtector.ProtectConfigJson(plainJson);
        row.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
        Asterly.Api.Plugins.SecretRedactor.RegisterKnownSecret(config.BotToken);
    }

    private static class SecretProtectorText
    {
        public static string Redact(string text) => Asterly.Api.Plugins.SecretRedactor.Redact(text);
    }
}
