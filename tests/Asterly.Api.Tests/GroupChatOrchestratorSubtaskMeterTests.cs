using System.Runtime.CompilerServices;
using System.Text.Json;
using Asterly.Api.Agents;
using Asterly.Api.Data;
using Asterly.Api.Orchestration;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using ChatMessage = Microsoft.Extensions.AI.ChatMessage;

namespace Asterly.Api.Tests;

/// <summary>
/// Issue 483: the research helper runs with the run's token meter (#460, GroupChatOrchestrator.cs CreateAgent call),
/// but every existing test built the agent through a fake factory that ignores the meter, so deleting the argument
/// kept the suite green. This test drives a real run through the real RuntimeAgentFactory and pins both the run
/// budget and the asterly.llm.tokens metric to the helper's tokens.
/// </summary>
public sealed class GroupChatOrchestratorSubtaskMeterTests
{
    // The marker is the helper agent's own instructions (ResearchSubagent.Create); the selector prompt never contains it.
    private const string HelperMarker = "read-only research helper";
    private const long HelperTokens = 42;
    private const long TurnTokens = 600;
    private const long SelectorTokens = 100;

    [Fact]
    public async Task ResearchHelperTokens_CountTowardTheRunBudgetAndTheTokensMetric()
    {
        using var meterServices = new ServiceCollection().AddMetrics().BuildServiceProvider();
        var meterFactory = meterServices.GetRequiredService<System.Diagnostics.Metrics.IMeterFactory>();
        using var metrics = new MetricCapture(meterFactory);

        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var _ = connection;
        var db = new AsterlyDbContext(new DbContextOptionsBuilder<AsterlyDbContext>()
            .UseSqlite(connection)
            .Options);
        await db.Database.EnsureCreatedAsync();
        await using var __ = db;

        var endpoint = new LlmEndpoint
        {
            Id = Guid.NewGuid(),
            Name = "default-llm",
            BaseUrl = "http://localhost:8080/v1",
            ApiKey = "test-key",
            ModelId = "test-model",
            IsDefault = true,
            // Bot turn 1 costs 600 and the helper 42. With the helper wired the run total is 642 >= 620 and the run
            // stops on the token limit; without it the total stays 600 and the run ends normally: the exact count
            // below is the gate. The speaker-selection call is not part of the run budget (SpeakerSelector has no meter).
            MaxTokensPerRun = 620
        };
        var bot = new BotDefinition
        {
            Id = Guid.NewGuid(),
            Name = "BotA",
            RoleDescription = "BotA role",
            SystemPrompt = "You are BotA.",
            IsEnabled = true,
            ApprovalPolicy = ApprovalPolicy.None,
            AvatarIcon = "Bot",
            AvatarColor = "#6366f1",
            LlmEndpointId = endpoint.Id,
            LlmEndpoint = endpoint
        };
        db.LlmEndpoints.Add(endpoint);
        db.Bots.Add(bot);
        var room = new ChatRoom
        {
            Id = Guid.NewGuid(),
            Name = "test-room",
            // Room filesystem tools make RuntimeAgentFactory hand the bot the research_subtask helper.
            AllowedFoldersJson = JsonSerializer.Serialize(new[] { Path.Combine(Path.GetTempPath(), "483-meter-wiring-room") }),
            MaxConsecutiveTurns = 50
        };
        db.ChatRooms.Add(room);
        db.RoomBots.Add(new RoomBot { ChatRoomId = room.Id, BotDefinitionId = bot.Id, DisplayOrder = 0 });
        await db.SaveChangesAsync();

        var client = new SubtaskRunChatClient();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Limits:MaxTurnsPerRun"] = "50",
                ["Limits:MaxTokensPerRun"] = "5000000"
            })
            .Build();
        var services = new ServiceCollection();
        var sharedConnection = connection;
        services.AddScoped(_ => new AsterlyDbContext(
            new DbContextOptionsBuilder<AsterlyDbContext>().UseSqlite(sharedConnection).Options));
        services.AddSingleton<ILlmClientFactory>(new StubFactory(client));
        services.AddSingleton<IRuntimeAgentFactory>(new RuntimeAgentFactory(new StubFactory(client)));
        services.AddSingleton(configuration);
        services.AddSingleton(new AsterlyMetrics(meterFactory));
        using var provider = services.BuildServiceProvider();
        var orchestrator = new GroupChatOrchestrator(
            provider.GetRequiredService<IServiceScopeFactory>(),
            new SpeakerSelector(new StubFactory(client)),
            new InMemoryRunRegistry(),
            outageRegistry: null);

        var events = new List<OrchestratorEvent>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await foreach (var ev in orchestrator.RunRoomTurnAsync(room.Id, "@BotA look this up").WithCancellation(timeout.Token))
        {
            events.Add(ev);
        }

        Assert.Empty(events.OfType<RunErrorEvent>());
        Assert.True(client.HelperCalls >= 1, "the bot never reached the research helper");

        var finished = Assert.Single(events.OfType<RunFinishedEvent>());
        Assert.True(finished.LimitReached);
        Assert.Equal("Token limit reached on endpoint 'default-llm' (642/620)", finished.Reason);
        Assert.Equal(642, metrics.Sum("asterly.llm.tokens", "source", "provider"));
    }

    private sealed class StubFactory(IChatClient client) : ILlmClientFactory
    {
        public IChatClient CreateClient(LlmEndpoint endpoint) => client;
    }

    /// <summary>Bot turn 1 asks for the helper; the helper answers; every model call reports provider usage.</summary>
    private sealed class SubtaskRunChatClient : IChatClient
    {
        private int _botStreamingCalls;
        private bool _speakerPicked;

        public int HelperCalls { get; private set; }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<Microsoft.Extensions.AI.ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            if (IsHelper(options))
            {
                HelperCalls++;
                return Task.FromResult(Usage(new ChatResponse(new ChatMessage(ChatRole.Assistant, "helper answer")), HelperTokens));
            }

            // Speaker selection: BotA once, then the run is left to finish on its own.
            var answer = _speakerPicked ? "DONE" : "BotA";
            _speakerPicked = true;
            return Task.FromResult(Usage(new ChatResponse(new ChatMessage(ChatRole.Assistant, answer)), SelectorTokens));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (IsHelper(options))
            {
                // The helper agent may reach the client through the streaming path instead.
                HelperCalls++;
                yield return new ChatResponseUpdate(ChatRole.Assistant, "helper answer");
                yield return new ChatResponseUpdate(ChatRole.Assistant,
                    [new UsageContent(new UsageDetails { TotalTokenCount = HelperTokens })]);
                await Task.CompletedTask;
                yield break;
            }

            if (++_botStreamingCalls == 1)
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant,
                [
                    new FunctionCallContent("call-subtask", ResearchSubagent.ToolName, new Dictionary<string, object?>
                    {
                        ["question"] = "which file defines the helper?"
                    })
                ]);
            }
            else
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant, "Done looking it up.");
                yield return new ChatResponseUpdate(ChatRole.Assistant,
                    [new UsageContent(new UsageDetails
                    {
                        InputTokenCount = TurnTokens / 2,
                        OutputTokenCount = TurnTokens - TurnTokens / 2,
                        TotalTokenCount = TurnTokens
                    })]);
            }

            await Task.CompletedTask;
        }

        // The helper's own agent is the only caller whose instructions carry the marker (SpeakerSelector never does).
        private static bool IsHelper(ChatOptions? options) =>
            options?.Instructions is { } instructions && instructions.Contains(HelperMarker, StringComparison.Ordinal);

        private static ChatResponse Usage(ChatResponse response, long tokens)
        {
            response.Usage = new UsageDetails { TotalTokenCount = tokens };
            return response;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
