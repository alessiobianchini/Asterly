using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Asterly.Api.Bridges;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Asterly.Api.Tests;

public partial class SettingsApiTests
{
    [Fact]
    public async Task TelegramBridgeHostedWhenDatabaseIsHealthy()
    {
        await using var fixture = CreateFixture();
        using var client = fixture.CreateClient();

        Assert.Contains(fixture.Services.GetServices<IHostedService>(), service => service is ChatBridgeService);
    }

    [Fact]
    public async Task TelegramSettingsResetOffsetWhenBotTokenChanges()
    {
        await using var fixture = CreateFixture();
        using var client = fixture.CreateClient();
        var store = fixture.Services.GetRequiredService<IChatBridgeConfigStore>();
        await store.PatchAsync(current => current with
        {
            BotToken = "old-token",
            LastConfirmedUpdateId = 123,
        }, CancellationToken.None);

        var response = await client.PutAsJsonAsync("/api/chat-bridge/telegram", new
        {
            enabled = false,
            writeEnabled = false,
            botToken = "new-token",
            boundRoomId = (Guid?)null,
            allowedChatIds = Array.Empty<long>(),
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(0, (await store.GetAsync(CancellationToken.None)).LastConfirmedUpdateId);
    }

    [Fact]
    public async Task TelegramOffsetPersistsInAppSettingsAcrossStoreInstances()
    {
        await using var fixture = CreateFixture();
        using var client = fixture.CreateClient();
        var store = fixture.Services.GetRequiredService<IChatBridgeConfigStore>();
        await store.PatchAsync(current => current with { LastConfirmedUpdateId = 123 }, CancellationToken.None);

        var restartedStore = ActivatorUtilities.CreateInstance<ChatBridgeConfigStore>(fixture.Services);
        Assert.Equal(123, (await restartedStore.GetAsync(CancellationToken.None)).LastConfirmedUpdateId);
    }

    [Fact]
    public async Task TelegramAllowedRoomsRoundTripAndRejectUnknownRooms()
    {
        await using var fixture = CreateFixture();
        using var client = fixture.CreateClient();
        var created = await client.PostAsJsonAsync("/api/rooms", new { name = "allowed-room" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var roomId = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        var response = await client.PutAsJsonAsync("/api/chat-bridge/telegram", new
        {
            enabled = false,
            writeEnabled = false,
            boundRoomId = roomId,
            allowedChatIds = new long[] { 42 },
            allowedRoomIds = new[] { roomId },
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var saved = await client.GetFromJsonAsync<JsonElement>("/api/chat-bridge/telegram");
        Assert.Equal(roomId, Assert.Single(saved.GetProperty("allowedRoomIds").EnumerateArray()).GetGuid());

        var invalid = await client.PutAsJsonAsync("/api/chat-bridge/telegram", new
        {
            enabled = false,
            writeEnabled = false,
            boundRoomId = roomId,
            allowedChatIds = new long[] { 42 },
            allowedRoomIds = new[] { Guid.NewGuid() },
        });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
    }

    [Fact]
    public async Task TelegramSettingsRejectGroupChatIds()
    {
        await using var fixture = CreateFixture();
        using var client = fixture.CreateClient();
        var response = await client.PutAsJsonAsync("/api/chat-bridge/telegram", new
        {
            enabled = false,
            writeEnabled = false,
            boundRoomId = (Guid?)null,
            allowedChatIds = new long[] { -42 },
        });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task TelegramAllowlistEditConflictsWithAChatPairedAfterLoad()
    {
        await using var fixture = CreateFixture();
        using var client = fixture.CreateClient();
        var store = fixture.Services.GetRequiredService<IChatBridgeConfigStore>();
        await store.PatchAsync(current => current with { AllowedChatIds = [42] }, CancellationToken.None);
        var loaded = await client.GetFromJsonAsync<JsonElement>("/api/chat-bridge/telegram");
        var tag = loaded.GetProperty("allowedChatIdsTag").GetString();

        // The chat pairs while the form is open, exactly as ChatBridgeProcessing appends it.
        await store.PatchAsync(current => current with
        {
            AllowedChatIds = current.AllowedChatIds.Append(999L).Distinct().ToArray(),
        }, CancellationToken.None);

        var response = await client.PutAsJsonAsync("/api/chat-bridge/telegram", new
        {
            enabled = false,
            writeEnabled = false,
            boundRoomId = (Guid?)null,
            allowedChatIds = new long[] { 42, 7 },
            allowedChatIdsTag = tag,
        });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains(999L, (await store.GetAsync(CancellationToken.None)).AllowedChatIds);
    }

    [Fact]
    public async Task TelegramAllowlistEditWithCurrentTagSaves()
    {
        await using var fixture = CreateFixture();
        using var client = fixture.CreateClient();
        var store = fixture.Services.GetRequiredService<IChatBridgeConfigStore>();
        await store.PatchAsync(current => current with { AllowedChatIds = [42] }, CancellationToken.None);
        var tag = (await client.GetFromJsonAsync<JsonElement>("/api/chat-bridge/telegram"))
            .GetProperty("allowedChatIdsTag").GetString();

        var response = await client.PutAsJsonAsync("/api/chat-bridge/telegram", new
        {
            enabled = false,
            writeEnabled = false,
            allowedChatIds = new long[] { 42, 7 },
            allowedChatIdsTag = tag,
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal([42L, 7L], (await store.GetAsync(CancellationToken.None)).AllowedChatIds);
    }

    [Fact]
    public async Task TelegramAllowlistTagIgnoresThePollerOffsetWrites()
    {
        await using var fixture = CreateFixture();
        using var client = fixture.CreateClient();
        var store = fixture.Services.GetRequiredService<IChatBridgeConfigStore>();
        await store.PatchAsync(current => current with { AllowedChatIds = [42] }, CancellationToken.None);
        var before = (await client.GetFromJsonAsync<JsonElement>("/api/chat-bridge/telegram"))
            .GetProperty("allowedChatIdsTag").GetString();

        // Every received update advances the offset; a tag over the whole config would then conflict forever.
        await store.PatchAsync(current => current with { LastConfirmedUpdateId = 123 }, CancellationToken.None);

        var after = (await client.GetFromJsonAsync<JsonElement>("/api/chat-bridge/telegram"))
            .GetProperty("allowedChatIdsTag").GetString();
        Assert.Equal(before, after);
    }

    [Fact]
    public async Task TelegramAllowlistWithoutTagSavesUnconditionally()
    {
        await using var fixture = CreateFixture();
        using var client = fixture.CreateClient();
        var store = fixture.Services.GetRequiredService<IChatBridgeConfigStore>();
        await store.PatchAsync(current => current with { AllowedChatIds = [42] }, CancellationToken.None);

        var response = await client.PutAsJsonAsync("/api/chat-bridge/telegram", new
        {
            enabled = false,
            writeEnabled = false,
            allowedChatIds = new long[] { 7 },
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal([7L], (await store.GetAsync(CancellationToken.None)).AllowedChatIds);
    }

    [Fact]
    public async Task TelegramClearedAllowlistWithCurrentTagDeletesEveryChat()
    {
        await using var fixture = CreateFixture();
        using var client = fixture.CreateClient();
        var store = fixture.Services.GetRequiredService<IChatBridgeConfigStore>();
        await store.PatchAsync(current => current with { AllowedChatIds = [42, 999] }, CancellationToken.None);
        var tag = (await client.GetFromJsonAsync<JsonElement>("/api/chat-bridge/telegram"))
            .GetProperty("allowedChatIdsTag").GetString();

        var response = await client.PutAsJsonAsync("/api/chat-bridge/telegram", new
        {
            enabled = false,
            writeEnabled = false,
            allowedChatIds = Array.Empty<long>(),
            allowedChatIdsTag = tag,
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Empty((await store.GetAsync(CancellationToken.None)).AllowedChatIds);
    }

    [Fact]
    public async Task TelegramStaleTagWithOmittedAllowlistKeepsTheServerList()
    {
        await using var fixture = CreateFixture();
        using var client = fixture.CreateClient();
        var store = fixture.Services.GetRequiredService<IChatBridgeConfigStore>();
        await store.PatchAsync(current => current with { AllowedChatIds = [42] }, CancellationToken.None);
        var tag = (await client.GetFromJsonAsync<JsonElement>("/api/chat-bridge/telegram"))
            .GetProperty("allowedChatIdsTag").GetString();
        await store.PatchAsync(current => current with { AllowedChatIds = [42, 999] }, CancellationToken.None);

        var response = await client.PutAsJsonAsync("/api/chat-bridge/telegram", new
        {
            enabled = true,
            writeEnabled = false,
            allowedChatIdsTag = tag,
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal([42L, 999L], (await store.GetAsync(CancellationToken.None)).AllowedChatIds);
    }
}
