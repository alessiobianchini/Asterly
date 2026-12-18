using System.Threading.Channels;
using Asterly.Api.Data;
using Asterly.Api.Orchestration;

namespace Asterly.Api.Bridges;

public sealed class ChatBridgeService(
    IChatBridgeConfigStore configStore,
    IChatBridgeProvider provider,
    ChatBridgeMessageProcessor processor,
    ChatBridgeNotificationForwarder notificationForwarder,
    RunNotificationFeed notifications,
    ILogger<ChatBridgeService> logger,
    TimeProvider? timeProvider = null) : BackgroundService
{
    public const string SettingsKey = "chat_bridge_telegram";
    private static readonly TimeSpan MaxUpdateAge = TimeSpan.FromMinutes(5);
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly Channel<OrchestratorEvent> _notificationQueue = Channel.CreateUnbounded<OrchestratorEvent>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        notifications.Published += OnNotification;
        try
        {
            await Task.WhenAll(PollAsync(stoppingToken), ForwardNotificationsAsync(stoppingToken));
        }
        finally
        {
            notifications.Published -= OnNotification;
            _notificationQueue.Writer.TryComplete();
        }
    }

    private void OnNotification(OrchestratorEvent item) => _notificationQueue.Writer.TryWrite(item);

    private async Task PollAsync(CancellationToken ct)
    {
        var delay = TimeSpan.FromSeconds(1);
        var outageLogged = false;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var config = await configStore.GetAsync(ct);
                var token = SecretProtector.Readable(config.BotToken);
                if (!config.Enabled || string.IsNullOrWhiteSpace(token))
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), _time, ct);
                    delay = TimeSpan.FromSeconds(1);
                    continue;
                }

                if (provider is TelegramChatBridgeProvider telegram)
                {
                    telegram.SetBotToken(token);
                }

                var lastConfirmed = config.LastConfirmedUpdateId;
                var updates = await provider.GetUpdatesAsync(lastConfirmed == 0 ? 0 : lastConfirmed + 1, ct);
                foreach (var update in updates.OrderBy(update => update.UpdateId))
                {
                    var current = await configStore.GetAsync(ct);
                    if (!string.Equals(SecretProtector.Readable(current.BotToken), token, StringComparison.Ordinal))
                    {
                        break;
                    }
                    if (update.UpdateId <= lastConfirmed)
                    {
                        continue;
                    }

                    if (update.MessageDate is { } date && date >= _time.GetUtcNow() - MaxUpdateAge)
                    {
                        await processor.ProcessAsync(update, ct);
                    }

                    var saved = await configStore.PatchAsync(current =>
                        string.Equals(SecretProtector.Readable(current.BotToken), token, StringComparison.Ordinal)
                            ? current with { LastConfirmedUpdateId = Math.Max(current.LastConfirmedUpdateId, update.UpdateId) }
                            : current, ct);
                    if (!string.Equals(SecretProtector.Readable(saved.BotToken), token, StringComparison.Ordinal))
                    {
                        break;
                    }
                    lastConfirmed = saved.LastConfirmedUpdateId;
                }

                if (outageLogged)
                {
                    logger.LogInformation("Telegram chat bridge recovered.");
                    outageLogged = false;
                }
                delay = TimeSpan.FromSeconds(1);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                if (!outageLogged)
                {
                    logger.LogWarning("Telegram chat bridge provider failed ({ExceptionType}).", ex.GetType().Name);
                    outageLogged = true;
                }

                delay = TimeSpan.FromMilliseconds(Math.Min(delay.TotalMilliseconds * 2, 30000));
            }

            await Task.Delay(delay, _time, ct);
        }
    }

    private async Task ForwardNotificationsAsync(CancellationToken ct)
    {
        await foreach (var item in _notificationQueue.Reader.ReadAllAsync(ct))
        {
            try
            {
                await notificationForwarder.ForwardAsync(item, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogWarning("Telegram chat bridge notification failed ({ExceptionType}).", ex.GetType().Name);
            }
        }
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
        await foreach (var item in orchestrator.RunRoomTurnAsync(roomId, text, ct, false, "Telegram")
                           .WithCancellation(ct))
        {
            if (item is RoomBusyEvent)
            {
                busy = true;
            }
            else if (item is BotMessageEndEvent botEnd)
            {
                sentFinal = true;
                if (!botEnd.Content.StartsWith("NEEDS-USER:", StringComparison.Ordinal))
                {
                    await SendTextAsync(provider, chatId, botEnd.Content, ct);
                }
            }
            else if (item is RunErrorEvent)
            {
                await SendTextAsync(provider, chatId, "The room could not complete the request.", ct);
            }
        }

        if (busy)
        {
            await SendTextAsync(provider, chatId, "Room busy: a run is already in progress.", ct);
        }
        else if (!sentFinal)
        {
            await SendTextAsync(provider, chatId, "The room completed without a final message.", ct);
        }
    }

    private static async Task SendTextAsync(
        IChatBridgeProvider provider,
        long chatId,
        string text,
        CancellationToken ct)
    {
        foreach (var part in ChatBridgeText.Split(
            Asterly.Api.Plugins.SecretRedactor.Redact(text), ChatBridgeText.TelegramLimit))
        {
            await provider.SendTextAsync(chatId, part, ct);
        }
    }
}
