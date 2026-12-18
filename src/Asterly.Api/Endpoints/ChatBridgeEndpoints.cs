using Asterly.Api.Bridges;
using Asterly.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Asterly.Api.Endpoints;

public static class ChatBridgeEndpoints
{
    public sealed record ChatBridgeSettingsResponse(
        bool Enabled,
        bool WriteEnabled,
        bool TokenConfigured,
        bool SecretUnreadable,
        Guid? BoundRoomId,
        IReadOnlyList<long> AllowedChatIds,
        IReadOnlyList<Guid> AllowedRoomIds,
        bool PairingCodeActive);

    public sealed record ChatBridgeSettingsRequest(
        bool Enabled,
        bool WriteEnabled,
        string? BotToken,
        Guid? BoundRoomId,
        IReadOnlyList<long>? AllowedChatIds,
        IReadOnlyList<Guid>? AllowedRoomIds);

    public sealed record PairingCodeResponse(string Code, DateTimeOffset ExpiresAt);

    public static IEndpointRouteBuilder MapChatBridgeEndpoints(this IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/chat-bridge/telegram", GetSettings);
        routes.MapPut("/api/chat-bridge/telegram", UpdateSettings);
        routes.MapPost("/api/chat-bridge/telegram/pairing-code", CreatePairingCode);
        return routes;
    }

    private static async Task<IResult> GetSettings(
        IChatBridgeConfigStore configStore,
        CancellationToken ct)
    {
        return Results.Ok(await BuildResponseAsync(configStore, ct));
    }

    private static async Task<IResult> UpdateSettings(
        ChatBridgeSettingsRequest request,
        AsterlyDbContext db,
        IChatBridgeConfigStore configStore,
        CancellationToken ct)
    {
        if (request.BoundRoomId is { } roomId)
        {
            var room = await db.ChatRooms.AsNoTracking()
                .FirstOrDefaultAsync(candidate => candidate.Id == roomId && !candidate.IsDirect && !candidate.IsArchived, ct);
            if (room is null)
            {
                return Results.BadRequest(new { error = "The bound room must be an existing active room." });
            }
        }

        var allowed = request.AllowedChatIds
            ?? [];
        if (allowed.Any(chatId => chatId <= 0))
        {
            return Results.BadRequest(new { error = "Allowed chat IDs must be positive private-chat IDs." });
        }
        allowed = allowed
            .Where(chatId => chatId > 0)
            .Distinct()
            .ToArray();

        var allowedRooms = request.AllowedRoomIds?.Distinct().ToArray();
        if (allowedRooms is { Length: > 0 })
        {
            var activeRoomCount = await db.ChatRooms.AsNoTracking()
                .CountAsync(room => allowedRooms.Contains(room.Id) && !room.IsDirect && !room.IsArchived, ct);
            if (activeRoomCount != allowedRooms.Length)
            {
                return Results.BadRequest(new { error = "Allowed rooms must be existing active rooms." });
            }
        }

        await configStore.PatchAsync(current => current with
        {
            Enabled = request.Enabled,
            WriteEnabled = request.WriteEnabled,
            BotToken = string.IsNullOrWhiteSpace(request.BotToken) ? current.BotToken : request.BotToken.Trim(),
            LastConfirmedUpdateId = !string.IsNullOrWhiteSpace(request.BotToken) &&
                                    !string.Equals(request.BotToken.Trim(), SecretProtector.Readable(current.BotToken), StringComparison.Ordinal)
                ? 0
                : current.LastConfirmedUpdateId,
            BoundRoomId = request.BoundRoomId,
            AllowedChatIds = request.AllowedChatIds is null ? current.AllowedChatIds : allowed,
            AllowedRoomIds = allowedRooms ?? current.AllowedRoomIds,
        }, ct);
        return Results.Ok(await BuildResponseAsync(configStore, ct));
    }

    private static async Task<IResult> CreatePairingCode(
        IChatBridgeConfigStore configStore,
        CancellationToken ct)
    {
        var existing = await configStore.GetAsync(ct);
        if (!existing.Enabled)
        {
            return Results.BadRequest(new { error = "Enable the Telegram bridge before creating a pairing code." });
        }
        if (string.IsNullOrWhiteSpace(existing.BotToken))
        {
            return Results.BadRequest(new { error = "Save a Telegram bot token before creating a pairing code." });
        }

        var created = ChatBridgePairing.CreateRandom(DateTimeOffset.UtcNow, TimeSpan.FromMinutes(10));
        await configStore.PatchAsync(current => current with
        {
            PairingCodeHash = created.Pairing.CodeHash,
            PairingExpiresAt = created.Pairing.ExpiresAt,
            PairingAttempts = 0,
        }, ct);
        return Results.Ok(new PairingCodeResponse(created.Code, created.Pairing.ExpiresAt));
    }

    private static async Task<ChatBridgeSettingsResponse> BuildResponseAsync(
        IChatBridgeConfigStore configStore,
        CancellationToken ct)
    {
        var config = await configStore.GetAsync(ct);
        var readableToken = SecretProtector.Readable(config.BotToken);
        return new ChatBridgeSettingsResponse(
            config.Enabled,
            config.WriteEnabled,
            !string.IsNullOrWhiteSpace(readableToken),
            !string.IsNullOrWhiteSpace(config.BotToken) && readableToken is null,
            config.BoundRoomId,
            config.AllowedChatIds,
            config.AllowedRoomIds ?? [],
            config.PairingCodeHash is not null &&
            config.PairingExpiresAt is { } expiry &&
            expiry > DateTimeOffset.UtcNow);
    }
}
