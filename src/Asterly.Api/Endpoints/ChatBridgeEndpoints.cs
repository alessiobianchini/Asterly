using System.Security.Cryptography;
using System.Text.Json;
using Asterly.Api.Bridges;
using Asterly.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Asterly.Api.Endpoints;

public static class ChatBridgeEndpoints
{
    public sealed record ChatBridgeSettingsResponse(
        bool Enabled,
        bool TokenConfigured,
        bool SecretUnreadable,
        Guid? BoundRoomId,
        IReadOnlyList<long> AllowedChatIds,
        bool PairingCodeActive);

    public sealed record ChatBridgeSettingsRequest(
        bool Enabled,
        string? BotToken,
        Guid? BoundRoomId,
        IReadOnlyList<long>? AllowedChatIds);

    public sealed record PairingCodeResponse(string Code, DateTimeOffset ExpiresAt);

    public static IEndpointRouteBuilder MapChatBridgeEndpoints(this IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/chat-bridge/telegram", GetSettings);
        routes.MapPut("/api/chat-bridge/telegram", UpdateSettings);
        routes.MapPost("/api/chat-bridge/telegram/pairing-code", CreatePairingCode);
        return routes;
    }

    private static async Task<IResult> GetSettings(
        AsterlyDbContext db,
        SecretProtector protector,
        CancellationToken ct)
    {
        var row = await db.AppSettings.AsNoTracking()
            .FirstOrDefaultAsync(setting => setting.Key == ChatBridgeService.SettingsKey, ct);
        var config = ReadConfig(row?.Value, protector);
        var readableToken = SecretProtector.Readable(config.BotToken);
        return Results.Ok(new ChatBridgeSettingsResponse(
            config.Enabled,
            !string.IsNullOrWhiteSpace(readableToken),
            !string.IsNullOrWhiteSpace(config.BotToken) && readableToken is null,
            config.BoundRoomId,
            config.AllowedChatIds,
            config.PairingCodeHash is not null &&
            config.PairingExpiresAt is { } expiry &&
            expiry > DateTimeOffset.UtcNow));
    }

    private static async Task<IResult> UpdateSettings(
        ChatBridgeSettingsRequest request,
        AsterlyDbContext db,
        SecretProtector protector,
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

        var row = await db.AppSettings.FirstOrDefaultAsync(
            setting => setting.Key == ChatBridgeService.SettingsKey, ct);
        var existing = ReadConfig(row?.Value, protector);
        var botToken = string.IsNullOrWhiteSpace(request.BotToken)
            ? existing.BotToken
            : request.BotToken.Trim();
        var allowed = (request.AllowedChatIds ?? existing.AllowedChatIds)
            .Where(chatId => chatId != 0)
            .Distinct()
            .ToArray();
        var config = existing with
        {
            Enabled = request.Enabled,
            BotToken = botToken,
            BoundRoomId = request.BoundRoomId,
            AllowedChatIds = allowed,
        };

        if (row is null)
        {
            row = new AppSetting { Key = ChatBridgeService.SettingsKey };
            db.AppSettings.Add(row);
        }

        var json = JsonSerializer.Serialize(config);
        row.Value = protector.ProtectConfigJson(json);
        row.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
        return Results.Ok(await BuildResponseAsync(db, protector, ct));
    }

    private static async Task<IResult> CreatePairingCode(
        AsterlyDbContext db,
        SecretProtector protector,
        CancellationToken ct)
    {
        var row = await db.AppSettings.FirstOrDefaultAsync(
            setting => setting.Key == ChatBridgeService.SettingsKey, ct);
        var existing = ReadConfig(row?.Value, protector);
        if (!existing.Enabled)
        {
            return Results.BadRequest(new { error = "Enable the Telegram bridge before creating a pairing code." });
        }
        if (string.IsNullOrWhiteSpace(existing.BotToken))
        {
            return Results.BadRequest(new { error = "Save a Telegram bot token before creating a pairing code." });
        }

        var code = Convert.ToHexString(RandomNumberGenerator.GetBytes(4))[..8];
        var expiresAt = DateTimeOffset.UtcNow.AddMinutes(10);
        var pairing = ChatBridgePairing.Create(code, DateTimeOffset.UtcNow, TimeSpan.FromMinutes(10));
        var config = existing with
        {
            PairingCodeHash = pairing.CodeHash,
            PairingExpiresAt = expiresAt,
        };

        if (row is null)
        {
            row = new AppSetting { Key = ChatBridgeService.SettingsKey };
            db.AppSettings.Add(row);
        }
        row.Value = protector.ProtectConfigJson(JsonSerializer.Serialize(config));
        row.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
        return Results.Ok(new PairingCodeResponse(code, expiresAt));
    }

    private static ChatBridgeConfig ReadConfig(string? json, SecretProtector protector)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new ChatBridgeConfig(false, [], null);
        }
        try
        {
            var readable = protector.UnprotectConfigJson(json);
            return JsonSerializer.Deserialize<ChatBridgeConfig>(readable,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                ?? new ChatBridgeConfig(false, [], null);
        }
        catch (JsonException)
        {
            return new ChatBridgeConfig(false, [], null);
        }
    }

    private static async Task<ChatBridgeSettingsResponse> BuildResponseAsync(
        AsterlyDbContext db,
        SecretProtector protector,
        CancellationToken ct)
    {
        var row = await db.AppSettings.AsNoTracking()
            .FirstOrDefaultAsync(setting => setting.Key == ChatBridgeService.SettingsKey, ct);
        var config = ReadConfig(row?.Value, protector);
        var readableToken = SecretProtector.Readable(config.BotToken);
        return new ChatBridgeSettingsResponse(
            config.Enabled,
            !string.IsNullOrWhiteSpace(readableToken),
            !string.IsNullOrWhiteSpace(config.BotToken) && readableToken is null,
            config.BoundRoomId,
            config.AllowedChatIds,
            config.PairingCodeHash is not null &&
            config.PairingExpiresAt is { } expiry &&
            expiry > DateTimeOffset.UtcNow);
    }
}
