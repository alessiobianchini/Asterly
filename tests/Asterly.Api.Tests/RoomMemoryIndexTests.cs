using Asterly.Api.Agents;
using Asterly.Api.Data;
using Asterly.Api.Orchestration;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using DataChatMessage = Asterly.Api.Data.ChatMessage;
using MeaiChatMessage = Microsoft.Extensions.AI.ChatMessage;

namespace Asterly.Api.Tests;

public class RoomMemoryIndexTests
{
    [Fact]
    public async Task TryCompactAsync_Success_IndexesTheCompactedSliceAndKeepsTheSummary()
    {
        await using var fixture = await MemoryFixture.CreateAsync();
        var room = await fixture.AddRoomAsync("alpha");
        var slice = Messages(room.Id,
            ("Architect", "We decided to use PostgreSQL for the billing service."),
            ("Reviewer", "Agreed, PR #42 covers the migration."));

        var compacted = await RoomMemoryCompactor.TryCompactAsync(
            fixture.Db, room, slice, new FixedChatClient("## Decisions\nPostgreSQL"), NullLogger.Instance, CancellationToken.None);

        Assert.True(compacted);
        Assert.Contains("PostgreSQL", room.MemorySummary);
        var chunk = Assert.Single(await fixture.Db.RoomMemoryChunks.ToListAsync());
        Assert.Equal(room.Id, chunk.ChatRoomId);
        Assert.Contains("[Architect]: We decided to use PostgreSQL", chunk.Content);
        Assert.Contains("Reviewer", chunk.Tags);

        var hits = await RoomMemoryIndex.SearchAsync(fixture.Db, room.Id, "postgresql migration", 5, CancellationToken.None);
        Assert.Equal(chunk.Id, Assert.Single(hits).Id);
    }

    [Fact]
    public async Task TryCompactAsync_Failure_IndexesNothing()
    {
        await using var fixture = await MemoryFixture.CreateAsync();
        var room = await fixture.AddRoomAsync("alpha");

        var compacted = await RoomMemoryCompactor.TryCompactAsync(
            fixture.Db, room, Messages(room.Id, ("User", "hello")), new FixedChatClient("  "), NullLogger.Instance, CancellationToken.None);

        Assert.False(compacted);
        Assert.Empty(await fixture.Db.RoomMemoryChunks.ToListAsync());
    }

    [Fact]
    public void BuildChunks_SplitsLongSlicesIntoBoundedChunks()
    {
        var roomId = Guid.NewGuid();
        var slice = Enumerable.Range(0, 10)
            .Select(i => ("Bot" + i, new string('x', 900)))
            .ToArray();

        var chunks = RoomMemoryIndex.BuildChunks(roomId, Messages(roomId, slice));

        Assert.True(chunks.Count > 1);
        Assert.All(chunks, c => Assert.True(c.Content.Length <= RoomMemoryIndex.MaxChunkChars));
        Assert.All(chunks, c => Assert.Equal(roomId, c.ChatRoomId));
    }

    [Fact]
    public async Task SearchAsync_IsScopedToTheRoomUnlessAllRooms()
    {
        await using var fixture = await MemoryFixture.CreateAsync();
        var alpha = await fixture.AddRoomAsync("alpha");
        var beta = await fixture.AddRoomAsync("beta");
        fixture.Db.RoomMemoryChunks.AddRange(
            RoomMemoryIndex.BuildChunks(alpha.Id, Messages(alpha.Id, ("Architect", "Redis cache chosen for sessions."))));
        fixture.Db.RoomMemoryChunks.AddRange(
            RoomMemoryIndex.BuildChunks(beta.Id, Messages(beta.Id, ("Architect", "Redis cluster sizing notes."))));
        await fixture.Db.SaveChangesAsync();

        var roomOnly = await RoomMemoryIndex.SearchAsync(fixture.Db, alpha.Id, "redis", 10, CancellationToken.None);
        var everywhere = await RoomMemoryIndex.SearchAsync(fixture.Db, null, "redis", 10, CancellationToken.None);

        Assert.Equal(alpha.Id, Assert.Single(roomOnly).ChatRoomId);
        Assert.Equal(2, everywhere.Count);
    }

    [Theory]
    [InlineData("\"unbalanced AND (")]
    [InlineData("NEAR(a b")]
    [InlineData("*")]
    [InlineData("   ")]
    public async Task SearchAsync_HostileOrEmptyQuery_DoesNotThrow(string query)
    {
        await using var fixture = await MemoryFixture.CreateAsync();
        var room = await fixture.AddRoomAsync("alpha");

        var hits = await RoomMemoryIndex.SearchAsync(fixture.Db, room.Id, query, 5, CancellationToken.None);

        Assert.Empty(hits);
    }

    [Fact]
    public async Task DeletingChunksOrTheirRoom_RemovesThemFromTheIndex()
    {
        await using var fixture = await MemoryFixture.CreateAsync();
        var room = await fixture.AddRoomAsync("alpha");
        fixture.Db.RoomMemoryChunks.AddRange(
            RoomMemoryIndex.BuildChunks(room.Id, Messages(room.Id, ("Architect", "Kafka topic naming convention."))));
        await fixture.Db.SaveChangesAsync();

        fixture.Db.ChatRooms.Remove(room);
        await fixture.Db.SaveChangesAsync();

        Assert.Empty(await RoomMemoryIndex.SearchAsync(fixture.Db, null, "kafka", 5, CancellationToken.None));
    }

    [Fact]
    public async Task EnsureSchemaAsync_IsIdempotentAndBackfillsExistingChunks()
    {
        await using var fixture = await MemoryFixture.CreateAsync(ensureIndexSchema: false);
        var room = await fixture.AddRoomAsync("alpha");
        fixture.Db.RoomMemoryChunks.AddRange(
            RoomMemoryIndex.BuildChunks(room.Id, Messages(room.Id, ("Architect", "Terraform state lives in blob storage."))));
        await fixture.Db.SaveChangesAsync();

        await RoomMemoryIndex.EnsureSchemaAsync(fixture.Db, CancellationToken.None);
        await RoomMemoryIndex.EnsureSchemaAsync(fixture.Db, CancellationToken.None);

        Assert.Single(await RoomMemoryIndex.SearchAsync(fixture.Db, room.Id, "terraform", 5, CancellationToken.None));
    }

    [Fact]
    public async Task MemorySearchTool_ReturnsMatchingChunksWithRoomName()
    {
        await using var fixture = await MemoryFixture.CreateAsync();
        var room = await fixture.AddRoomAsync("alpha");
        fixture.Db.RoomMemoryChunks.AddRange(
            RoomMemoryIndex.BuildChunks(room.Id, Messages(room.Id, ("Architect", "The API gateway rate limit is 100 rps."))));
        await fixture.Db.SaveChangesAsync();
        var tool = RoomMemoryIndex.CreateSearchTool(fixture.ScopeFactory, room.Id);

        var result = await tool.InvokeAsync(new AIFunctionArguments { ["query"] = "rate limit" });

        Assert.Equal("memory_search", tool.Name);
        var text = result?.ToString() ?? string.Empty;
        Assert.Contains("alpha", text);
        Assert.Contains("100 rps", text);
    }

    [Fact]
    public async Task MemorySearchTool_NoMatch_SaysSo()
    {
        await using var fixture = await MemoryFixture.CreateAsync();
        var room = await fixture.AddRoomAsync("alpha");
        var tool = RoomMemoryIndex.CreateSearchTool(fixture.ScopeFactory, room.Id);

        var result = await tool.InvokeAsync(new AIFunctionArguments { ["query"] = "nothing" });

        Assert.Contains("No indexed room memory", result?.ToString());
    }

    [Fact]
    public void MemorySearch_IsClassifiedAsReadOnly()
    {
        Assert.True(ApprovalClassificationRegistry.IsKnownLowRiskTool("memory_search"));
        Assert.False(ApprovalClassificationRegistry.RequiresApproval(
            "memory_search", null, ApprovalMode.Normal, new Dictionary<string, ApprovalTier>()));
    }

    [Fact]
    public void RuntimeAgentFactory_WithScopeFactoryAndRoom_AddsMemorySearchTool()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var factory = new RuntimeAgentFactory(
            new FixedLlmClientFactory(),
            scopeFactory: services.GetRequiredService<IServiceScopeFactory>());
        var bot = new BotDefinition { Id = Guid.NewGuid(), Name = "Bot", SystemPrompt = "x", ApprovalPolicy = ApprovalPolicy.None };
        var endpoint = new LlmEndpoint { Id = Guid.NewGuid(), Name = "e", BaseUrl = "http://localhost/v1", ModelId = "m" };

        var withRoom = factory.CreateAgent(bot, endpoint, roomId: Guid.NewGuid());
        var withoutRoom = factory.CreateAgent(bot, endpoint);

        Assert.Contains(ToolNames(withRoom), n => n == "memory_search");
        Assert.DoesNotContain(ToolNames(withoutRoom), n => n == "memory_search");
    }

    private static IEnumerable<string> ToolNames(Microsoft.Agents.AI.AIAgent agent) =>
        agent.GetService<Microsoft.Agents.AI.ChatClientAgentOptions>()?.ChatOptions?.Tools?.Select(t => t.Name) ?? [];

    private static List<DataChatMessage> Messages(Guid roomId, params (string Sender, string Content)[] items) =>
        items.Select((item, i) => new DataChatMessage
        {
            Id = Guid.NewGuid(),
            ChatRoomId = roomId,
            Role = "assistant",
            SenderName = item.Sender,
            Content = item.Content,
            CreatedAt = DateTimeOffset.UtcNow.AddMinutes(i)
        }).ToList();

    private sealed class MemoryFixture : IAsyncDisposable
    {
        private readonly SqliteConnection connection;
        private readonly ServiceProvider services;

        private MemoryFixture(SqliteConnection connection, ServiceProvider services)
        {
            this.connection = connection;
            this.services = services;
            Db = services.GetRequiredService<AsterlyDbContext>();
        }

        public AsterlyDbContext Db { get; }
        public IServiceScopeFactory ScopeFactory => services.GetRequiredService<IServiceScopeFactory>();

        public static async Task<MemoryFixture> CreateAsync(bool ensureIndexSchema = true)
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var services = new ServiceCollection()
                .AddDbContext<AsterlyDbContext>(o => o.UseSqlite(connection), ServiceLifetime.Transient)
                .BuildServiceProvider();
            var fixture = new MemoryFixture(connection, services);
            await fixture.Db.Database.EnsureCreatedAsync();
            if (ensureIndexSchema)
            {
                await RoomMemoryIndex.EnsureSchemaAsync(fixture.Db, CancellationToken.None);
            }

            return fixture;
        }

        public async Task<ChatRoom> AddRoomAsync(string name)
        {
            var room = new ChatRoom { Id = Guid.NewGuid(), Name = name };
            Db.ChatRooms.Add(room);
            await Db.SaveChangesAsync();
            return room;
        }

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            await services.DisposeAsync();
            await connection.DisposeAsync();
        }
    }

    private sealed class FixedLlmClientFactory : ILlmClientFactory
    {
        public IChatClient CreateClient(LlmEndpoint endpoint) => new FixedChatClient("ok");
    }

    private sealed class FixedChatClient(string reply) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<MeaiChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChatResponse(new MeaiChatMessage(ChatRole.Assistant, reply)));

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<MeaiChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
