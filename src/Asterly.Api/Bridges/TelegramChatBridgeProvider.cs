using System.Net.Http.Json;
using System.Text.Json.Serialization;

namespace Asterly.Api.Bridges;

public sealed record ChatBridgeUpdate(long UpdateId, long ChatId, string Text);

public interface IChatBridgeProvider
{
    Task<IReadOnlyList<ChatBridgeUpdate>> GetUpdatesAsync(long offset, CancellationToken ct);
    Task SendTextAsync(long chatId, string text, CancellationToken ct);
}

public sealed class TelegramChatBridgeProvider(
    IHttpClientFactory httpClientFactory) : IChatBridgeProvider
{
    private string? _botToken;

    public void SetBotToken(string botToken) => Volatile.Write(ref _botToken, botToken);

    public async Task<IReadOnlyList<ChatBridgeUpdate>> GetUpdatesAsync(long offset, CancellationToken ct)
    {
        var botToken = Volatile.Read(ref _botToken);
        if (string.IsNullOrWhiteSpace(botToken))
        {
            return [];
        }

        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"https://api.telegram.org/bot{botToken}/getUpdates");
        request.Content = JsonContent.Create(new
        {
            offset,
            timeout = 25,
            allowed_updates = new[] { "message" },
        });

        using var response = await httpClientFactory.CreateClient(nameof(TelegramChatBridgeProvider))
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"Telegram getUpdates returned {(int)response.StatusCode}.");
        }

        var payload = await response.Content.ReadFromJsonAsync<TelegramResponse>(cancellationToken: ct);
        if (payload?.Ok != true)
        {
            throw new InvalidOperationException("Telegram getUpdates returned an unsuccessful response.");
        }

        return payload.Result
            .Where(update => update.Message?.Chat is not null && !string.IsNullOrWhiteSpace(update.Message.Text))
            .Select(update => new ChatBridgeUpdate(
                update.UpdateId,
                update.Message!.Chat!.Id,
                update.Message.Text!))
            .ToArray();
    }

    public async Task SendTextAsync(long chatId, string text, CancellationToken ct)
    {
        var botToken = Volatile.Read(ref _botToken);
        if (string.IsNullOrWhiteSpace(botToken))
        {
            throw new InvalidOperationException("Telegram bot token is not configured.");
        }

        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"https://api.telegram.org/bot{botToken}/sendMessage");
        request.Content = JsonContent.Create(new
        {
            chat_id = chatId,
            text,
            disable_web_page_preview = true,
        });

        using var response = await httpClientFactory.CreateClient(nameof(TelegramChatBridgeProvider))
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"Telegram sendMessage returned {(int)response.StatusCode}.");
        }
    }

    private sealed class TelegramResponse
    {
        [JsonPropertyName("ok")]
        public bool Ok { get; init; }

        [JsonPropertyName("result")]
        public List<TelegramUpdate> Result { get; init; } = [];
    }

    private sealed class TelegramUpdate
    {
        [JsonPropertyName("update_id")]
        public long UpdateId { get; init; }

        [JsonPropertyName("message")]
        public TelegramMessage? Message { get; init; }
    }

    private sealed class TelegramMessage
    {
        [JsonPropertyName("chat")]
        public TelegramChat? Chat { get; init; }

        [JsonPropertyName("text")]
        public string? Text { get; init; }
    }

    private sealed class TelegramChat
    {
        [JsonPropertyName("id")]
        public long Id { get; init; }
    }
}
