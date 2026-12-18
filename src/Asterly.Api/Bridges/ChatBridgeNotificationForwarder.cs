using Asterly.Api.Orchestration;
using Asterly.Api.Plugins;
using Asterly.Api.Data;

namespace Asterly.Api.Bridges;

public sealed class ChatBridgeNotificationForwarder(
    IChatBridgeConfigStore configStore,
    IChatBridgeProvider provider,
    ILogger<ChatBridgeNotificationForwarder> logger)
{
    public async Task ForwardAsync(OrchestratorEvent item, CancellationToken ct)
    {
        var text = item switch
        {
            ApprovalRequiredEvent => "A room is waiting for tool approval. Open Asterly to review; Telegram cannot approve tool calls.",
            RunErrorEvent => "A room run failed. Open Asterly to review the error.",
            BotMessageEndEvent bot when bot.Content.StartsWith("NEEDS-USER:", StringComparison.Ordinal) =>
                bot.Content,
            _ => null,
        };
        if (text is null)
        {
            return;
        }

        var config = await configStore.GetAsync(ct);
        if (!config.Enabled || config.BoundRoomId != item.RoomId)
        {
            return;
        }

        var token = SecretProtector.Readable(config.BotToken);
        if (string.IsNullOrWhiteSpace(token))
        {
            return;
        }

        if (provider is TelegramChatBridgeProvider telegram)
        {
            telegram.SetBotToken(token);
        }

        foreach (var chatId in config.AllowedChatIds.Where(chatId => chatId > 0))
        {
            try
            {
                foreach (var part in ChatBridgeText.Split(SecretRedactor.Redact(text), ChatBridgeText.TelegramLimit))
                {
                    await provider.SendTextAsync(chatId, part, ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning("Telegram chat bridge notification failed ({ExceptionType}).", ex.GetType().Name);
            }
        }
    }
}
