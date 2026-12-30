using Asterly.Api.Agents;
using Asterly.Api.Data;
using Asterly.Api.Orchestration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Asterly.Api.Tests;

public partial class GroupChatOrchestratorTests
{
    private static LlmOutageRecoveryService CreateOutageService(AsterlyDbContext db, IChatClient client)
    {
        var connection = db.Database.GetDbConnection();
        var services = new ServiceCollection();
        services.AddScoped(_ => new AsterlyDbContext(new DbContextOptionsBuilder<AsterlyDbContext>().UseSqlite(connection).Options));
        services.AddSingleton<ILlmClientFactory>(new StubLlmClientFactory(client));
        var provider = services.BuildServiceProvider();
        return new LlmOutageRecoveryService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            new LlmOutageRegistry(),
            new ConfigurationBuilder().Build(),
            NullLogger<LlmOutageRecoveryService>.Instance);
    }

    [Fact]
    public async Task OutageProbe_EndpointAnswers_ReportsRoomHealthy()
    {
        var (db, conn) = await CreateSqliteDbAsync();
        await using var _ = conn;
        await using var __ = db;
        var endpoint = CreateDefaultEndpoint();
        var room = await SeedRoomAsync(db, endpoint, 1, CreateBot("BotA", endpoint));
        var client = new FlakyChatClient();
        client.ResponseSteps.Enqueue(FlakyChatClient.Reply("pong"));

        var healthy = await CreateOutageService(db, client).ProbeRoomAsync(room.Id, CancellationToken.None);

        Assert.True(healthy);
        Assert.Equal(1, client.ResponseCalls);
    }

    [Fact]
    public async Task OutageGiveUp_StoresASystemNoteInTheRoom()
    {
        var (db, conn) = await CreateSqliteDbAsync();
        await using var _ = conn;
        await using var __ = db;
        var endpoint = CreateDefaultEndpoint();
        var room = await SeedRoomAsync(db, endpoint, 1, CreateBot("BotA", endpoint));

        await CreateOutageService(db, new FlakyChatClient()).RecordGiveUpAsync(room.Id, "Automatic recovery stopped.", CancellationToken.None);

        // Role "system" is what keeps the note out of the model's context (issue 413).
        var note = Assert.Single(await db.ChatMessages.AsNoTracking().Where(m => m.ChatRoomId == room.Id && m.Role == "system").ToListAsync());
        Assert.Equal("Asterly", note.SenderName);
        Assert.Equal("Automatic recovery stopped.", note.Content);
    }

    [Fact]
    public async Task OutageProbe_EndpointStillFailing_ReportsRoomDown()
    {
        var (db, conn) = await CreateSqliteDbAsync();
        await using var _ = conn;
        await using var __ = db;
        var endpoint = CreateDefaultEndpoint();
        var room = await SeedRoomAsync(db, endpoint, 1, CreateBot("BotA", endpoint));
        var client = new FlakyChatClient();
        client.ResponseSteps.Enqueue(FlakyChatClient.Throw(TransientError("503")));

        var healthy = await CreateOutageService(db, client).ProbeRoomAsync(room.Id, CancellationToken.None);

        Assert.False(healthy);
    }

    [Fact]
    public async Task OutageProbe_BotWithoutExplicitEndpoint_ProbesTheDefaultEndpoint()
    {
        var (db, conn) = await CreateSqliteDbAsync();
        await using var _ = conn;
        await using var __ = db;
        var endpoint = CreateDefaultEndpoint();
        var bot = CreateBot("BotA", endpoint);
        bot.LlmEndpoint = null;
        bot.LlmEndpointId = null;
        var room = await SeedRoomAsync(db, endpoint, 1, bot);
        var client = new FlakyChatClient();
        client.ResponseSteps.Enqueue(FlakyChatClient.Reply("pong"));

        var healthy = await CreateOutageService(db, client).ProbeRoomAsync(room.Id, CancellationToken.None);

        Assert.True(healthy);
        Assert.Equal(1, client.ResponseCalls);
    }

    [Fact]
    public async Task OutageProbe_BotWithoutExplicitEndpointAndDefaultDown_ReportsRoomDown()
    {
        var (db, conn) = await CreateSqliteDbAsync();
        await using var _ = conn;
        await using var __ = db;
        var endpoint = CreateDefaultEndpoint();
        var bot = CreateBot("BotA", endpoint);
        bot.LlmEndpoint = null;
        bot.LlmEndpointId = null;
        var room = await SeedRoomAsync(db, endpoint, 1, bot);
        var client = new FlakyChatClient();
        client.ResponseSteps.Enqueue(FlakyChatClient.Throw(TransientError("503")));

        var healthy = await CreateOutageService(db, client).ProbeRoomAsync(room.Id, CancellationToken.None);

        Assert.False(healthy);
    }

    [Fact]
    public async Task OutageProbe_RoomWithoutBots_ReportsRoomDown()
    {
        var (db, conn) = await CreateSqliteDbAsync();
        await using var _ = conn;
        await using var __ = db;

        var healthy = await CreateOutageService(db, new FlakyChatClient()).ProbeRoomAsync(Guid.NewGuid(), CancellationToken.None);

        Assert.False(healthy);
    }
}
