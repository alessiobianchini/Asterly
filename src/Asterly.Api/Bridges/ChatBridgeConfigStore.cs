using System.Text.Json;
using Asterly.Api.Data;
using Asterly.Api.Orchestration;
using Asterly.Api.Plugins;
using Microsoft.EntityFrameworkCore;

namespace Asterly.Api.Bridges;

public sealed class ChatBridgeConfigStore(
    IServiceScopeFactory scopeFactory,
    SecretProtector secretProtector,
    ILogger<ChatBridgeConfigStore> logger) : IChatBridgeConfigStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    public async Task<ChatBridgeConfig> GetAsync(CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
        var value = await db.AppSettings.AsNoTracking()
            .Where(setting => setting.Key == ChatBridgeService.SettingsKey)
            .Select(setting => setting.Value)
            .FirstOrDefaultAsync(ct);
        return Deserialize(value);
    }

    public async Task<ChatBridgeConfig> PatchAsync(
        Func<ChatBridgeConfig, ChatBridgeConfig> patch,
        CancellationToken ct)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
            var row = await db.AppSettings.FirstOrDefaultAsync(
                setting => setting.Key == ChatBridgeService.SettingsKey, ct);
            var current = Deserialize(row?.Value);
            var updated = patch(current);
            // A patch that returns the config untouched (the #977 conflict path) must write nothing: serializing and
            // re-encrypting the same value still bumps UpdatedAt, so a rejected save would look like a real change.
            if (ReferenceEquals(current, updated))
            {
                return updated;
            }

            if (row is null)
            {
                row = new AppSetting { Key = ChatBridgeService.SettingsKey };
                db.AppSettings.Add(row);
            }

            row.Value = secretProtector.ProtectConfigJson(JsonSerializer.Serialize(updated));
            row.UpdatedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(ct);
            SecretRedactor.RegisterKnownSecret(SecretProtector.Readable(updated.BotToken));
            return updated;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private ChatBridgeConfig Deserialize(string? stored)
    {
        if (string.IsNullOrWhiteSpace(stored))
        {
            return new ChatBridgeConfig(false, [], null);
        }

        try
        {
            var json = secretProtector.UnprotectConfigJson(stored);
            var config = JsonSerializer.Deserialize<ChatBridgeConfig>(json, JsonOptions);
            if (config is null)
            {
                return new ChatBridgeConfig(false, [], null);
            }

            var token = SecretProtector.Readable(config.BotToken);
            if (SecretProtector.IsUnreadable(config.BotToken))
            {
                logger.LogWarning("Telegram chat bridge token is unreadable; the bridge remains disabled.");
                return config with { Enabled = false };
            }

            SecretRedactor.RegisterKnownSecret(token);
            return config;
        }
        catch (JsonException)
        {
            logger.LogWarning("Telegram chat bridge settings are invalid; the bridge remains disabled.");
            return new ChatBridgeConfig(false, [], null);
        }
    }
}

public sealed class ChatBridgeRoomReader(
    IServiceScopeFactory scopeFactory,
    InMemoryRunRegistry runRegistry) : IChatBridgeRoomReader
{
    public async Task<string> GetStatusAsync(Guid? roomId, bool isRunning, CancellationToken ct)
    {
        if (roomId is not { } id)
        {
            return "Room: not bound; run active: no; last bot: none";
        }

        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
        var roomName = await db.ChatRooms.AsNoTracking()
            .Where(room => room.Id == id)
            .Select(room => room.Name)
            .FirstOrDefaultAsync(ct);
        var lastBot = await db.ChatMessages.AsNoTracking()
            .Where(message => message.ChatRoomId == id && message.Role == "assistant")
            .OrderByDescending(message => message.CreatedAt)
            .Select(message => message.SenderName)
            .FirstOrDefaultAsync(ct);
        var active = isRunning || runRegistry.IsRunActive(id);
        return $"Room: {roomName ?? "not found"}; run active: {(active ? "yes" : "no")}; last bot: {lastBot ?? "none"}";
    }

    public async Task<Guid?> FindRoomAsync(string name, CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
        return await db.ChatRooms.AsNoTracking()
            .Where(room => !room.IsDirect && !room.IsArchived && room.Name.ToLower() == name.ToLower())
            .Select(room => (Guid?)room.Id)
            .FirstOrDefaultAsync(ct);
    }
}
