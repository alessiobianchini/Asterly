using System.Security.Cryptography;
using System.Text;

namespace Asterly.Api.Bridges;

public sealed record ChatBridgeConfig(
    bool Enabled,
    IReadOnlyList<long> AllowedChatIds,
    Guid? BoundRoomId,
    string? BotToken = null,
    string? PairingCodeHash = null,
    DateTimeOffset? PairingExpiresAt = null)
{
    public static ChatBridgeConfig DisabledWithAllowed(IReadOnlyList<long> allowedChatIds, Guid? boundRoomId) =>
        new(false, allowedChatIds, boundRoomId);

    public bool IsChatAllowed(long chatId) => AllowedChatIds.Contains(chatId);
}

public enum ChatBridgeCommandKind
{
    Text,
    Status,
    Stop,
    Room,
    Pair,
    Unsupported,
}

public sealed record ChatBridgeCommand(ChatBridgeCommandKind Kind, string? Argument = null);

public static class ChatBridgeCommands
{
    public static ChatBridgeCommand Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return new(ChatBridgeCommandKind.Text);
        }

        var trimmed = text.Trim();
        if (!trimmed.StartsWith('/'))
        {
            return new(ChatBridgeCommandKind.Text, trimmed);
        }

        var separator = trimmed.IndexOfAny([' ', '\t']);
        var name = separator >= 0 ? trimmed[..separator].ToLowerInvariant() : trimmed.ToLowerInvariant();
        var argument = separator >= 0 ? trimmed[(separator + 1)..].Trim() : null;
        return name switch
        {
            "/status" when string.IsNullOrEmpty(argument) => new(ChatBridgeCommandKind.Status),
            "/stop" when string.IsNullOrEmpty(argument) => new(ChatBridgeCommandKind.Stop),
            "/room" when !string.IsNullOrWhiteSpace(argument) => new(ChatBridgeCommandKind.Room, argument),
            "/pair" when !string.IsNullOrWhiteSpace(argument) => new(ChatBridgeCommandKind.Pair, argument),
            _ => new(ChatBridgeCommandKind.Unsupported),
        };
    }
}

public sealed class ChatBridgePairing
{
    public ChatBridgePairing(string codeHash, DateTimeOffset expiresAt)
    {
        CodeHash = codeHash;
        ExpiresAt = expiresAt;
    }

    public string CodeHash { get; }
    public DateTimeOffset ExpiresAt { get; }

    public static ChatBridgePairing Create(string code, DateTimeOffset now, TimeSpan lifetime) =>
        new(Hash(code), now.Add(lifetime));

    public bool TryMatch(string code, DateTimeOffset now)
    {
        if (now >= ExpiresAt)
        {
            return false;
        }

        var candidate = Hash(code);
        return CryptographicOperations.FixedTimeEquals(
            Convert.FromHexString(CodeHash),
            Convert.FromHexString(candidate));
    }

    private static string Hash(string code) =>
        Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(code.Trim().ToUpperInvariant())));
}

public static class ChatBridgeText
{
    public const int TelegramLimit = 4096;

    public static IReadOnlyList<string> Split(string text, int providerLimit)
    {
        if (providerLimit <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(providerLimit));
        }
        if (string.IsNullOrEmpty(text))
        {
            return [];
        }
        if (text.Length <= providerLimit)
        {
            return [text];
        }

        var parts = new List<string>();
        var remaining = text.AsSpan();
        while (remaining.Length > providerLimit)
        {
            var preferred = remaining[..providerLimit];
            var cut = preferred.LastIndexOf("\n\n");
            if (cut < providerLimit / 2)
            {
                cut = preferred.LastIndexOf('\n');
            }
            if (cut < providerLimit / 2)
            {
                cut = preferred.LastIndexOf(' ');
            }
            if (cut < 1)
            {
                cut = providerLimit;
                if (cut < remaining.Length && char.IsHighSurrogate(remaining[cut - 1]) && char.IsLowSurrogate(remaining[cut]))
                {
                    cut--;
                }
            }
            else
            {
                cut++;
            }

            parts.Add(remaining[..cut].ToString());
            remaining = remaining[cut..];
        }
        if (!remaining.IsEmpty)
        {
            parts.Add(remaining.ToString());
        }
        return parts;
    }
}
