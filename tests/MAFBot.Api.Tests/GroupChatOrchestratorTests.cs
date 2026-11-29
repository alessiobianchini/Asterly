using System.Runtime.CompilerServices;
using MAFBot.Api.Agents;
using MAFBot.Api.Data;
using MAFBot.Api.Orchestration;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace MAFBot.Api.Tests;

public class GroupChatOrchestratorTests
{
    private static async Task<(MafBotDbContext Db, SqliteConnection Connection)> CreateSqliteDbAsync()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();

        var options = new DbContextOptionsBuilder<MafBotDbContext>()
            .UseSqlite(connection)
            .Options;

        var db = new MafBotDbContext(options);
        await db.Database.EnsureCreatedAsync();
        return (db, connection);
    }

    private static LlmEndpoint CreateDefaultEndpoint() => new()
    {
        Id = Guid.NewGuid(),
        Name = "default-llm",
        BaseUrl = "http://localhost:8080/v1",
        ApiKey = "test-key",
        ModelId = "test-model",
        IsDefault = true
    };

    private static BotDefinition CreateBot(
        string name,
        LlmEndpoint endpoint,
        ApprovalPolicy policy = ApprovalPolicy.None,
        string avatarIcon = "Bot",
        string avatarColor = "#6366f1") => new()
    {
        Id = Guid.NewGuid(),
        Name = name,
        RoleDescription = $"{name} role",
        SystemPrompt = $"You are {name}.",
        IsEnabled = true,
        ApprovalPolicy = policy,
        AvatarIcon = avatarIcon,
        AvatarColor = avatarColor,
        LlmEndpointId = endpoint.Id,
        LlmEndpoint = endpoint
    };

    private static async Task<ChatRoom> SeedRoomAsync(
        MafBotDbContext db,
        LlmEndpoint endpoint,
        int maxConsecutiveTurns = 6,
        params BotDefinition[] bots)
    {
        db.LlmEndpoints.Add(endpoint);
        db.Bots.AddRange(bots);

        var room = new ChatRoom
        {
            Id = Guid.NewGuid(),
            Name = "test-room",
            MaxConsecutiveTurns = maxConsecutiveTurns
        };
        db.ChatRooms.Add(room);

        for (var i = 0; i < bots.Length; i++)
        {
            db.RoomBots.Add(new RoomBot
            {
                ChatRoomId = room.Id,
                BotDefinitionId = bots[i].Id,
                DisplayOrder = i
            });
        }

        await db.SaveChangesAsync();
        return room;
    }

    private static GroupChatOrchestrator CreateOrchestrator(
        MafBotDbContext db,
        IChatClient chatClient,
        InMemoryRunRegistry? registry = null)
    {
        var clientFactory = new StubLlmClientFactory(chatClient);
        var agentFactory = new RuntimeAgentFactory(clientFactory);
        var selector = new SpeakerSelector(clientFactory);

        var connection = db.Database.GetDbConnection();
        var services = new ServiceCollection();
        services.AddScoped(_ =>
        {
            var options = new DbContextOptionsBuilder<MafBotDbContext>()
                .UseSqlite(connection)
                .Options;
            return new MafBotDbContext(options);
        });
        services.AddSingleton<ILlmClientFactory>(clientFactory);
        services.AddSingleton<IRuntimeAgentFactory>(agentFactory);
        var provider = services.BuildServiceProvider();

        return new GroupChatOrchestrator(
            provider.GetRequiredService<IServiceScopeFactory>(),
            selector,
            registry ?? new InMemoryRunRegistry());
    }

    [Fact]
    public async Task RunRoomTurnAsync_WithAtMention_SelectsMentionedBotFirstCaseInsensitively()
    {
        var (db, conn) = await CreateSqliteDbAsync();
        await using var _ = conn;
        await using var __ = db;

        var endpoint = CreateDefaultEndpoint();
        var architect = CreateBot("Architect", endpoint, avatarIcon: "Cpu", avatarColor: "#10b981");
        var reviewer = CreateBot("Reviewer", endpoint, avatarIcon: "Shield", avatarColor: "#f59e0b");
        var room = await SeedRoomAsync(db, endpoint, 6, architect, reviewer);

        var fakeClient = new ScriptedChatClient(
            selectorResponses: ["DONE"],
            botResponses: new Dictionary<string, Queue<string>>
            {
                ["Reviewer"] = new(["Review complete."])
            });

        var orchestrator = CreateOrchestrator(db, fakeClient);
        var events = new List<OrchestratorEvent>();

        await foreach (var evt in orchestrator.RunRoomTurnAsync(room.Id, "Hey @reviewer please check this."))
        {
            events.Add(evt);
        }

        var startEvent = Assert.Single(events.OfType<BotMessageStartEvent>());
        Assert.Equal(reviewer.Id, startEvent.BotId);
        Assert.Equal("Reviewer", startEvent.BotName);
        Assert.Equal("Shield", startEvent.AvatarIcon);
        Assert.Equal("#f59e0b", startEvent.AvatarColor);

        var endEvent = Assert.Single(events.OfType<BotMessageEndEvent>());
        Assert.Equal("Review complete.", endEvent.Content);

        var finished = Assert.Single(events.OfType<RunFinishedEvent>());
        Assert.Equal(1, finished.TurnsCompleted);

        var savedMessages = await db.ChatMessages.OrderBy(m => m.CreatedAt).ToListAsync();
        Assert.Equal(2, savedMessages.Count);
        Assert.Equal("user", savedMessages[0].Role);
        Assert.Equal("assistant", savedMessages[1].Role);
        Assert.Equal(reviewer.Id, savedMessages[1].BotDefinitionId);
    }

    [Fact]
    public async Task RunRoomTurnAsync_AutonomousSelection_CallsSpeakerSelectorAndStopsOnDone()
    {
        var (db, conn) = await CreateSqliteDbAsync();
        await using var _ = conn;
        await using var __ = db;

        var endpoint = CreateDefaultEndpoint();
        var architect = CreateBot("Architect", endpoint);
        var coder = CreateBot("Coder", endpoint);
        var room = await SeedRoomAsync(db, endpoint, 6, architect, coder);

        var fakeClient = new ScriptedChatClient(
            selectorResponses: ["Architect", "Coder", "DONE"],
            botResponses: new Dictionary<string, Queue<string>>
            {
                ["Architect"] = new(["Here is the design."]),
                ["Coder"] = new(["Here is the implementation."])
            });

        var orchestrator = CreateOrchestrator(db, fakeClient);
        var events = new List<OrchestratorEvent>();

        await foreach (var evt in orchestrator.RunRoomTurnAsync(room.Id, "Build a cache."))
        {
            events.Add(evt);
        }

        var starts = events.OfType<BotMessageStartEvent>().ToList();
        Assert.Equal(2, starts.Count);
        Assert.Equal("Architect", starts[0].BotName);
        Assert.Equal("Coder", starts[1].BotName);

        Assert.Contains(events, e => e is BotMessageDeltaEvent);
        var finished = Assert.Single(events.OfType<RunFinishedEvent>());
        Assert.Equal(2, finished.TurnsCompleted);
    }

    [Fact]
    public async Task RunRoomTurnAsync_CapsRunawayLoopAtMaxConsecutiveTurns()
    {
        var (db, conn) = await CreateSqliteDbAsync();
        await using var _ = conn;
        await using var __ = db;

        var endpoint = CreateDefaultEndpoint();
        var botA = CreateBot("BotA", endpoint);
        var room = await SeedRoomAsync(db, endpoint, maxConsecutiveTurns: 6, botA);

        var fakeClient = new ScriptedChatClient(
            selectorResponses: ["BotA", "BotA", "BotA", "BotA", "BotA", "BotA", "BotA", "BotA"],
            botResponses: new Dictionary<string, Queue<string>>
            {
                ["BotA"] = new(["1", "2", "3", "4", "5", "6", "7", "8"])
            });

        var orchestrator = CreateOrchestrator(db, fakeClient);
        var events = new List<OrchestratorEvent>();

        await foreach (var evt in orchestrator.RunRoomTurnAsync(room.Id, "Discuss forever."))
        {
            events.Add(evt);
        }

        var ends = events.OfType<BotMessageEndEvent>().ToList();
        Assert.Equal(6, ends.Count);

        var finished = Assert.Single(events.OfType<RunFinishedEvent>());
        Assert.Equal(6, finished.TurnsCompleted);
    }

    [Fact]
    public async Task RunRoomTurnAsync_MalformedSelectorOutput_GracefullyEndsRoundWithoutThrowing()
    {
        var (db, conn) = await CreateSqliteDbAsync();
        await using var _ = conn;
        await using var __ = db;

        var endpoint = CreateDefaultEndpoint();
        var botA = CreateBot("BotA", endpoint);
        var room = await SeedRoomAsync(db, endpoint, 6, botA);

        var fakeClient = new ScriptedChatClient(
            selectorResponses: ["**`NonExistentBot`** — I think nobody should speak!"],
            botResponses: new Dictionary<string, Queue<string>>());

        var orchestrator = CreateOrchestrator(db, fakeClient);
        var events = new List<OrchestratorEvent>();

        await foreach (var evt in orchestrator.RunRoomTurnAsync(room.Id, "Hello?"))
        {
            events.Add(evt);
        }

        Assert.Empty(events.OfType<BotMessageStartEvent>());
        Assert.Empty(events.OfType<RunErrorEvent>());
        var finished = Assert.Single(events.OfType<RunFinishedEvent>());
        Assert.Equal(0, finished.TurnsCompleted);
    }

    [Fact]
    public async Task RunRoomTurnAsync_ApprovalPolicyAlways_PausesAndResumesOnApproval()
    {
        var (db, conn) = await CreateSqliteDbAsync();
        await using var _ = conn;
        await using var __ = db;

        var endpoint = CreateDefaultEndpoint();
        var deployer = CreateBot("Deployer", endpoint, policy: ApprovalPolicy.Always);
        var room = await SeedRoomAsync(db, endpoint, 6, deployer);

        var fakeClient = new ScriptedChatClient(
            selectorResponses: ["Deployer", "DONE"],
            botResponses: new Dictionary<string, Queue<string>>
            {
                ["Deployer"] = new(["Ready to deploy v2.0."])
            });

        var registry = new InMemoryRunRegistry();
        var orchestrator = CreateOrchestrator(db, fakeClient, registry);
        var events = new List<OrchestratorEvent>();

        await using var enumerator = orchestrator.RunRoomTurnAsync(room.Id, "Deploy now.").GetAsyncEnumerator();
        ApprovalRequiredEvent? approvalEvent = null;

        while (await enumerator.MoveNextAsync())
        {
            events.Add(enumerator.Current);
            if (enumerator.Current is ApprovalRequiredEvent req)
            {
                approvalEvent = req;
                break;
            }
        }

        Assert.NotNull(approvalEvent);
        var pendingInDb = await db.PendingApprovals.AsNoTracking().SingleAsync(a => a.Id == approvalEvent.ApprovalId);
        Assert.Equal("Pending", pendingInDb.Status);

        var resolveTask = Task.Run(async () =>
        {
            await Task.Delay(50);
            var resolved = await orchestrator.ResolveApprovalAsync(approvalEvent.ApprovalId, true, "LGTM");
            Assert.True(resolved);
        });

        while (await enumerator.MoveNextAsync())
        {
            events.Add(enumerator.Current);
        }

        await resolveTask;

        Assert.Empty(events.OfType<RunErrorEvent>());
        var updatedApproval = await db.PendingApprovals.AsNoTracking().SingleAsync(a => a.Id == approvalEvent.ApprovalId);
        Assert.Equal("Approved", updatedApproval.Status);
        Assert.Equal("LGTM", updatedApproval.Comment);

        Assert.Single(events.OfType<BotMessageEndEvent>());
        var finished = Assert.Single(events.OfType<RunFinishedEvent>());
        Assert.Equal(1, finished.TurnsCompleted);
    }

    [Fact]
    public async Task RunRoomTurnAsync_MultiMentionDelegation_ExecutesAllTaggedBotsAndProvidesRoster()
    {
        var (db, conn) = await CreateSqliteDbAsync();
        await using var _ = conn;
        await using var __ = db;

        var endpoint = CreateDefaultEndpoint();
        var architect = CreateBot("Architect", endpoint, policy: ApprovalPolicy.None);
        var developer = CreateBot("Developer", endpoint, policy: ApprovalPolicy.None);
        var qa = CreateBot("QAEngineer", endpoint, policy: ApprovalPolicy.None);
        var room = await SeedRoomAsync(db, endpoint, 6, architect, developer, qa);

        var fakeClient = new ScriptedChatClient(
            selectorResponses: ["DONE"],
            botResponses: new Dictionary<string, Queue<string>>
            {
                ["Architect"] = new(["@Developer implement feature X and @QAEngineer write tests for it."]),
                ["Developer"] = new(["Feature X implemented."]),
                ["QAEngineer"] = new(["Tests written and passing."])
            });

        var orchestrator = CreateOrchestrator(db, fakeClient);
        var events = new List<OrchestratorEvent>();

        await foreach (var ev in orchestrator.RunRoomTurnAsync(room.Id, "@Architect coordinate the team."))
        {
            events.Add(ev);
        }

        Assert.Empty(events.OfType<RunErrorEvent>());
        var starts = events.OfType<BotMessageStartEvent>().Select(e => e.BotName).ToList();
        Assert.Equal(["Architect", "Developer", "QAEngineer"], starts);

        var finished = Assert.Single(events.OfType<RunFinishedEvent>());
        Assert.Equal(3, finished.TurnsCompleted);
    }

    [Fact]
    public async Task RunRoomTurnAsync_DirectRoom_ExecutesSingleTurnWithoutSelectorLlm()
    {
        var (db, conn) = await CreateSqliteDbAsync();
        await using var _ = conn;
        await using var __ = db;

        var endpoint = CreateDefaultEndpoint();
        var solo = CreateBot("SoloBot", endpoint, policy: ApprovalPolicy.None);
        var room = await SeedRoomAsync(db, endpoint, 6, solo);
        room.IsDirect = true;
        room.DirectBotId = solo.Id;
        room.MaxConsecutiveTurns = 1;
        await db.SaveChangesAsync();

        var fakeClient = new ScriptedChatClient(
            selectorResponses: [],
            botResponses: new Dictionary<string, Queue<string>>
            {
                ["SoloBot"] = new(["Direct answer from SoloBot."])
            });

        var orchestrator = CreateOrchestrator(db, fakeClient);
        var events = new List<OrchestratorEvent>();

        await foreach (var ev in orchestrator.RunRoomTurnAsync(room.Id, "Hello directly"))
        {
            events.Add(ev);
        }

        Assert.Empty(events.OfType<RunErrorEvent>());
        var start = Assert.Single(events.OfType<BotMessageStartEvent>());
        Assert.Equal("SoloBot", start.BotName);
        var finished = Assert.Single(events.OfType<RunFinishedEvent>());
        Assert.Equal(1, finished.TurnsCompleted);
    }

    [Fact]
    public async Task RunRoomTurnAsync_UnlimitedTurns_LoopSupervisorStopsRepetitiveTurns()
    {
        var (db, conn) = await CreateSqliteDbAsync();
        await using var _ = conn;
        await using var __ = db;

        var endpoint = CreateDefaultEndpoint();
        var botA = CreateBot("BotA", endpoint, policy: ApprovalPolicy.None);
        var botB = CreateBot("BotB", endpoint, policy: ApprovalPolicy.None);
        var room = await SeedRoomAsync(db, endpoint, maxConsecutiveTurns: 0, botA, botB);

        var selectorResponses = Enumerable.Range(0, 12)
            .Select(i => i % 2 == 0 ? "BotA" : "BotB")
            .ToArray();

        var fakeClient = new ScriptedChatClient(
            selectorResponses: selectorResponses,
            botResponses: new Dictionary<string, Queue<string>>
            {
                ["BotA"] = new(Enumerable.Repeat("Same repetitive status from A.", 10)),
                ["BotB"] = new(Enumerable.Repeat("Same repetitive status from B.", 10))
            });

        var orchestrator = CreateOrchestrator(db, fakeClient);
        var events = new List<OrchestratorEvent>();

        await foreach (var ev in orchestrator.RunRoomTurnAsync(room.Id, "Keep working until done"))
        {
            events.Add(ev);
        }

        Assert.Empty(events.OfType<RunErrorEvent>());
        var finished = Assert.Single(events.OfType<RunFinishedEvent>());
        Assert.InRange(finished.TurnsCompleted, 1, 49);
        Assert.Equal("Loop supervisor detected repetitive turns", finished.Reason);
    }

    [Fact]
    public async Task RunRoomTurnAsync_SelectorReturnsDoneOnUserMessage_FallsBackToFirstBot()
    {
        var (db, conn) = await CreateSqliteDbAsync();
        await using var _ = conn;
        await using var __ = db;

        var endpoint = CreateDefaultEndpoint();
        var botA = CreateBot("BotA", endpoint, policy: ApprovalPolicy.None);
        var botB = CreateBot("BotB", endpoint, policy: ApprovalPolicy.None);
        var room = await SeedRoomAsync(db, endpoint, maxConsecutiveTurns: 6, botA, botB);

        var fakeClient = new ScriptedChatClient(
            selectorResponses: ["DONE", "DONE"],
            botResponses: new Dictionary<string, Queue<string>>
            {
                ["BotA"] = new(["Fallback response from BotA."])
            });

        var orchestrator = CreateOrchestrator(db, fakeClient);
        var events = new List<OrchestratorEvent>();

        await foreach (var ev in orchestrator.RunRoomTurnAsync(room.Id, "Please answer this"))
        {
            events.Add(ev);
        }

        Assert.Empty(events.OfType<RunErrorEvent>());
        var start = Assert.Single(events.OfType<BotMessageStartEvent>());
        Assert.Equal("BotA", start.BotName);
        var finished = Assert.Single(events.OfType<RunFinishedEvent>());
        Assert.Equal(1, finished.TurnsCompleted);
    }

    [Fact]
    public async Task RunRoomTurnAsync_StripsRedundantLeadingSpeakerPrefixes()
    {
        var (db, conn) = await CreateSqliteDbAsync();
        await using var _ = conn;
        await using var __ = db;

        var endpoint = CreateDefaultEndpoint();
        var botA = CreateBot("BotA", endpoint, policy: ApprovalPolicy.None);
        var room = await SeedRoomAsync(db, endpoint, maxConsecutiveTurns: 1, botA);
        room.IsDirect = true;
        room.DirectBotId = botA.Id;
        await db.SaveChangesAsync();

        var fakeClient = new ScriptedChatClient(
            selectorResponses: [],
            botResponses: new Dictionary<string, Queue<string>>
            {
                ["BotA"] = new(["[BotA]: [BotA]: Clean answer"])
            });

        var orchestrator = CreateOrchestrator(db, fakeClient);
        var events = new List<OrchestratorEvent>();

        await foreach (var ev in orchestrator.RunRoomTurnAsync(room.Id, "Hello"))
        {
            events.Add(ev);
        }

        Assert.Empty(events.OfType<RunErrorEvent>());
        var streamedText = string.Concat(events.OfType<BotMessageDeltaEvent>().Select(e => e.Delta));
        Assert.Equal("Clean answer", streamedText);
        var saved = await db.ChatMessages
            .Where(m => m.ChatRoomId == room.Id && m.Role == "assistant")
            .SingleAsync();
        Assert.Equal("Clean answer", saved.Content);
    }

    [Fact]
    public async Task RunRoomTurnAsync_EmptyBotResponseWithoutTools_DoesNotPersistEmptyMessageAndEndsRun()
    {
        var (db, conn) = await CreateSqliteDbAsync();
        await using var _ = conn;
        await using var __ = db;

        var endpoint = CreateDefaultEndpoint();
        var botA = CreateBot("BotA", endpoint, policy: ApprovalPolicy.None);
        var room = await SeedRoomAsync(db, endpoint, maxConsecutiveTurns: 6, botA);
        room.IsDirect = true;
        room.DirectBotId = botA.Id;
        await db.SaveChangesAsync();

        var fakeClient = new ScriptedChatClient(
            selectorResponses: [],
            botResponses: new Dictionary<string, Queue<string>>
            {
                ["BotA"] = new(["[BotA]:   "])
            });

        var orchestrator = CreateOrchestrator(db, fakeClient);
        var events = new List<OrchestratorEvent>();

        await foreach (var ev in orchestrator.RunRoomTurnAsync(room.Id, "Hello"))
        {
            events.Add(ev);
        }

        Assert.Empty(events.OfType<RunErrorEvent>());
        var finished = Assert.Single(events.OfType<RunFinishedEvent>());
        Assert.Equal(0, finished.TurnsCompleted);
        Assert.Equal("Bot produced an empty response", finished.Reason);
        Assert.Empty(await db.ChatMessages.Where(m => m.ChatRoomId == room.Id && m.Role == "assistant").ToListAsync());
    }

    [Fact]
    public async Task RunRoomTurnAsync_UnlimitedTurns_AllowsDistinctFourTurnDiscussion()
    {
        var (db, conn) = await CreateSqliteDbAsync();
        await using var _ = conn;
        await using var __ = db;

        var endpoint = CreateDefaultEndpoint();
        var botA = CreateBot("BotA", endpoint, policy: ApprovalPolicy.None);
        var botB = CreateBot("BotB", endpoint, policy: ApprovalPolicy.None);
        var room = await SeedRoomAsync(db, endpoint, maxConsecutiveTurns: 0, botA, botB);

        var fakeClient = new ScriptedChatClient(
            selectorResponses: ["BotA", "BotB", "BotA", "BotB", "DONE"],
            botResponses: new Dictionary<string, Queue<string>>
            {
                ["BotA"] = new(["Initial proposal", "Updated proposal addressing comment 1"]),
                ["BotB"] = new(["Review comment 1", "Final sign-off"])
            });

        var orchestrator = CreateOrchestrator(db, fakeClient);
        var events = new List<OrchestratorEvent>();

        await foreach (var ev in orchestrator.RunRoomTurnAsync(room.Id, "Discuss and conclude"))
        {
            events.Add(ev);
        }

        Assert.Empty(events.OfType<RunErrorEvent>());
        var finished = Assert.Single(events.OfType<RunFinishedEvent>());
        Assert.Equal(4, finished.TurnsCompleted);
        Assert.NotEqual("Loop supervisor detected repetitive turns", finished.Reason);
    }

    [Fact]
    public void PluginConfigHelper_RedactConfigJson_RedactsNestedAndDerivativeSecretKeys()
    {
        var raw = """{"auth":{"bearerToken":"secret-123"},"connectionString":"Data Source=ext.db","name":"ok"}""";
        var redacted = MAFBot.Api.Plugins.PluginConfigHelper.RedactConfigJson(raw);

        Assert.DoesNotContain("secret-123", redacted);
        Assert.DoesNotContain("Data Source=ext.db", redacted);
        Assert.Contains("ok", redacted);
    }

    [Fact]
    public async Task SqlReadOnlyPluginProvider_RejectsMissingOrInternalDatabase()
    {
        var provider = new MAFBot.Api.Plugins.SqlReadOnlyPluginProvider();
        var emptyEntry = new PluginRegistryEntry
        {
            Id = Guid.NewGuid(),
            Name = "sql-empty",
            Kind = MAFBot.Api.Plugins.SqlReadOnlyPluginProvider.PluginKind,
            IsEnabled = true,
            ConfigJson = "{}"
        };
        var emptyResult = await provider.TestConnectionAsync(emptyEntry, CancellationToken.None);
        Assert.False(emptyResult.Ok);

        var internalEntry = new PluginRegistryEntry
        {
            Id = Guid.NewGuid(),
            Name = "sql-internal",
            Kind = MAFBot.Api.Plugins.SqlReadOnlyPluginProvider.PluginKind,
            EndpointOrCommand = "Data Source=mafbot.db",
            IsEnabled = true,
            ConfigJson = "{}"
        };
        var internalResult = await provider.TestConnectionAsync(internalEntry, CancellationToken.None);
        Assert.False(internalResult.Ok);
        Assert.Contains("forbidden", internalResult.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RunRoomTurnAsync_CriticalDecisionToolCall_PausesAndAbortsWhenRejected()
    {
        var (db, conn) = await CreateSqliteDbAsync();
        await using var _ = conn;
        await using var __ = db;

        var endpoint = CreateDefaultEndpoint();
        var architect = CreateBot("Architect", endpoint, policy: ApprovalPolicy.CriticalOnly);
        var room = await SeedRoomAsync(db, endpoint, 6, architect);

        var toolCallContent = new FunctionCallContent(
            callId: "call-1",
            name: CriticalDecisionTools.ProposeCriticalDecisionToolName,
            arguments: new Dictionary<string, object?>
            {
                ["title"] = "Migrate to Postgres",
                ["rationale"] = "Better concurrency",
                ["impact"] = "Requires downtime"
            });

        var fakeClient = new ScriptedChatClient(
            selectorResponses: ["Architect"],
            botToolCalls: new Dictionary<string, Queue<FunctionCallContent>>
            {
                ["Architect"] = new([toolCallContent])
            });

        var orchestrator = CreateOrchestrator(db, fakeClient);
        var events = new List<OrchestratorEvent>();

        await using var enumerator = orchestrator.RunRoomTurnAsync(room.Id, "Should we migrate?").GetAsyncEnumerator();
        ApprovalRequiredEvent? approvalEvent = null;

        while (await enumerator.MoveNextAsync())
        {
            events.Add(enumerator.Current);
            if (enumerator.Current is ApprovalRequiredEvent req)
            {
                approvalEvent = req;
                break;
            }
        }

        Assert.NotNull(approvalEvent);
        Assert.Equal("Migrate to Postgres", approvalEvent.Title);
        Assert.Equal("Better concurrency", approvalEvent.Rationale);
        Assert.Equal("Requires downtime", approvalEvent.Impact);

        var resolveTask = Task.Run(async () =>
        {
            await Task.Delay(50);
            var resolved = await orchestrator.ResolveApprovalAsync(approvalEvent.ApprovalId, false, "Too risky");
            Assert.True(resolved);
        });

        while (await enumerator.MoveNextAsync())
        {
            events.Add(enumerator.Current);
        }

        await resolveTask;

        Assert.Empty(events.OfType<RunErrorEvent>());
        var updatedApproval = await db.PendingApprovals.SingleAsync(a => a.Id == approvalEvent.ApprovalId);
        Assert.Equal("Rejected", updatedApproval.Status);
        Assert.Equal("Too risky", updatedApproval.Comment);

        var finished = Assert.Single(events.OfType<RunFinishedEvent>());
        Assert.Contains("Rejected", finished.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CancelRoomRun_CancelsActiveRunImmediately()
    {
        var (db, conn) = await CreateSqliteDbAsync();
        await using var _ = conn;
        await using var __ = db;

        var endpoint = CreateDefaultEndpoint();
        var slowBot = CreateBot("SlowBot", endpoint);
        var room = await SeedRoomAsync(db, endpoint, 6, slowBot);

        var streamingStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fakeClient = new SlowStreamingChatClient(streamingStarted);

        var orchestrator = CreateOrchestrator(db, fakeClient);
        var events = new List<OrchestratorEvent>();

        var runTask = Task.Run(async () =>
        {
            await foreach (var evt in orchestrator.RunRoomTurnAsync(room.Id, "@SlowBot take your time"))
            {
                events.Add(evt);
            }
        });

        await streamingStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var cancelled = orchestrator.CancelRoomRun(room.Id);
        Assert.True(cancelled);

        await runTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(fakeClient.WasCancelled);
    }

    [Fact]
    public async Task RunRoomTurnAsync_CriticalDecisionToolCall_ResumesAndPersistsWhenApproved()
    {
        var (db, conn) = await CreateSqliteDbAsync();
        await using var _ = conn;
        await using var __ = db;

        var endpoint = CreateDefaultEndpoint();
        var architect = CreateBot("Architect", endpoint, policy: ApprovalPolicy.CriticalOnly);
        var room = await SeedRoomAsync(db, endpoint, 6, architect);

        var toolCallContent = new FunctionCallContent(
            callId: "call-1",
            name: CriticalDecisionTools.ProposeCriticalDecisionToolName,
            arguments: new Dictionary<string, object?>
            {
                ["title"] = "Migrate to Postgres",
                ["rationale"] = "Better concurrency",
                ["impact"] = "Requires downtime"
            });

        var fakeClient = new ScriptedChatClient(
            selectorResponses: ["Architect", "DONE"],
            botResponses: new Dictionary<string, Queue<string>>
            {
                ["Architect"] = new(["Migration plan approved and finalized."])
            },
            botToolCalls: new Dictionary<string, Queue<FunctionCallContent>>
            {
                ["Architect"] = new([toolCallContent])
            });

        var orchestrator = CreateOrchestrator(db, fakeClient);
        var events = new List<OrchestratorEvent>();

        await using var enumerator = orchestrator.RunRoomTurnAsync(room.Id, "Should we migrate?").GetAsyncEnumerator();
        ApprovalRequiredEvent? approvalEvent = null;

        while (await enumerator.MoveNextAsync())
        {
            events.Add(enumerator.Current);
            if (enumerator.Current is ApprovalRequiredEvent req)
            {
                approvalEvent = req;
                break;
            }
        }

        Assert.NotNull(approvalEvent);

        var resolveTask = Task.Run(async () =>
        {
            await Task.Delay(50);
            var resolved = await orchestrator.ResolveApprovalAsync(approvalEvent.ApprovalId, true, "Proceed");
            Assert.True(resolved);
        });

        while (await enumerator.MoveNextAsync())
        {
            events.Add(enumerator.Current);
        }

        await resolveTask;

        Assert.Empty(events.OfType<RunErrorEvent>());
        var updatedApproval = await db.PendingApprovals.AsNoTracking().SingleAsync(a => a.Id == approvalEvent.ApprovalId);
        Assert.Equal("Approved", updatedApproval.Status);

        var endEvent = Assert.Single(events.OfType<BotMessageEndEvent>());
        Assert.Equal("Migration plan approved and finalized.", endEvent.Content);

        var finished = Assert.Single(events.OfType<RunFinishedEvent>());
        Assert.Equal(1, finished.TurnsCompleted);
    }

    [Fact]
    public void ExtractMentionedBot_MultipleMentions_SelectsEarliestMentionInMessage()
    {
        var endpoint = CreateDefaultEndpoint();
        var architect = CreateBot("Architect", endpoint);
        var bob = CreateBot("Bob", endpoint);
        var selector = new SpeakerSelector(new StubLlmClientFactory(new ScriptedChatClient([])));

        var selected = selector.ExtractMentionedBot("Hey @Bob, ask @Architect", [architect, bob]);

        Assert.NotNull(selected);
        Assert.Equal("Bob", selected.Name);
    }

    [Fact]
    public async Task RunRoomTurnAsync_CancelledWhileWaitingForApproval_MarksPendingApprovalCancelled()
    {
        var (db, conn) = await CreateSqliteDbAsync();
        await using var _ = conn;
        await using var __ = db;

        var endpoint = CreateDefaultEndpoint();
        var deployer = CreateBot("Deployer", endpoint, policy: ApprovalPolicy.Always);
        var room = await SeedRoomAsync(db, endpoint, 6, deployer);

        var fakeClient = new ScriptedChatClient(
            selectorResponses: ["Deployer"],
            botResponses: new Dictionary<string, Queue<string>>
            {
                ["Deployer"] = new(["Ready to deploy."])
            });

        var orchestrator = CreateOrchestrator(db, fakeClient);
        var events = new List<OrchestratorEvent>();

        await using var enumerator = orchestrator.RunRoomTurnAsync(room.Id, "Deploy").GetAsyncEnumerator();
        ApprovalRequiredEvent? approvalEvent = null;

        while (await enumerator.MoveNextAsync())
        {
            events.Add(enumerator.Current);
            if (enumerator.Current is ApprovalRequiredEvent req)
            {
                approvalEvent = req;
                break;
            }
        }

        Assert.NotNull(approvalEvent);
        Assert.True(orchestrator.CancelRoomRun(room.Id));

        while (await enumerator.MoveNextAsync())
        {
            events.Add(enumerator.Current);
        }

        var approvalInDb = await db.PendingApprovals.SingleAsync(a => a.Id == approvalEvent.ApprovalId);
        Assert.Equal("Cancelled", approvalInDb.Status);
        Assert.NotNull(approvalInDb.ResolvedAt);

        Assert.False(await orchestrator.ResolveApprovalAsync(approvalEvent.ApprovalId, true, "Too late"));
        var finished = Assert.Single(events.OfType<RunFinishedEvent>());
        Assert.Equal("Cancelled", finished.Reason);
    }

    [Fact]
    public async Task RunRoomTurnAsync_ApprovalPolicyAlways_RejectedStillEmitsBotMessageEndEvent()
    {
        var (db, conn) = await CreateSqliteDbAsync();
        await using var _ = conn;
        await using var __ = db;

        var endpoint = CreateDefaultEndpoint();
        var deployer = CreateBot("Deployer", endpoint, policy: ApprovalPolicy.Always);
        var room = await SeedRoomAsync(db, endpoint, 6, deployer);

        var fakeClient = new ScriptedChatClient(
            selectorResponses: ["Deployer"],
            botResponses: new Dictionary<string, Queue<string>>
            {
                ["Deployer"] = new(["Draft response."])
            });

        var orchestrator = CreateOrchestrator(db, fakeClient);
        var events = new List<OrchestratorEvent>();

        await using var enumerator = orchestrator.RunRoomTurnAsync(room.Id, "Deploy").GetAsyncEnumerator();
        ApprovalRequiredEvent? approvalEvent = null;

        while (await enumerator.MoveNextAsync())
        {
            events.Add(enumerator.Current);
            if (enumerator.Current is ApprovalRequiredEvent req)
            {
                approvalEvent = req;
                break;
            }
        }

        Assert.NotNull(approvalEvent);
        var resolveTask = Task.Run(async () =>
        {
            await Task.Delay(50);
            Assert.True(await orchestrator.ResolveApprovalAsync(approvalEvent.ApprovalId, false, "No"));
        });

        while (await enumerator.MoveNextAsync())
        {
            events.Add(enumerator.Current);
        }

        await resolveTask;

        Assert.Single(events.OfType<BotMessageStartEvent>());
        Assert.Single(events.OfType<BotMessageEndEvent>());
        var finished = Assert.Single(events.OfType<RunFinishedEvent>());
        Assert.Equal("Approval rejected", finished.Reason);
    }

    [Fact]
    public async Task RunRoomTurnAsync_UnhandledLlmException_EmitsRunErrorEvent()
    {
        var (db, conn) = await CreateSqliteDbAsync();
        await using var _ = conn;
        await using var __ = db;

        var endpoint = CreateDefaultEndpoint();
        var botA = CreateBot("BotA", endpoint);
        var room = await SeedRoomAsync(db, endpoint, 6, botA);

        var orchestrator = CreateOrchestrator(db, new ThrowingChatClient());
        var events = new List<OrchestratorEvent>();

        await foreach (var evt in orchestrator.RunRoomTurnAsync(room.Id, "@BotA hi"))
        {
            events.Add(evt);
        }

        var error = Assert.Single(events.OfType<RunErrorEvent>());
        Assert.Contains("LLM failure", error.Error);
    }

    [Fact]
    public async Task RunRoomTurnAsync_StripsCrossBotAndSpacedPrefixes_LiveAndPersisted()
    {
        var (db, conn) = await CreateSqliteDbAsync();
        await using var _ = conn;
        await using var __ = db;

        var endpoint = CreateDefaultEndpoint();
        var botA = CreateBot("BotA", endpoint);
        var botB = CreateBot("BotB", endpoint);
        var room = await SeedRoomAsync(db, endpoint, maxConsecutiveTurns: 1, botA, botB);

        // Streams one character per update to exercise the live prefix buffer.
        var orchestrator = CreateOrchestrator(db, new CharStreamingChatClient("[BotA]: [ BotB ] risposta"));
        var events = new List<OrchestratorEvent>();

        await foreach (var ev in orchestrator.RunRoomTurnAsync(room.Id, "@BotA hi"))
        {
            events.Add(ev);
        }

        Assert.Empty(events.OfType<RunErrorEvent>());
        Assert.Equal("risposta", string.Concat(events.OfType<BotMessageDeltaEvent>().Select(e => e.Delta)));
        Assert.Equal("risposta", Assert.Single(events.OfType<BotMessageEndEvent>()).Content);
        var saved = await db.ChatMessages.SingleAsync(m => m.ChatRoomId == room.Id && m.Role == "assistant");
        Assert.Equal("risposta", saved.Content);
    }

    [Fact]
    public async Task RunRoomTurnAsync_ProlongedToolFreePingPong_StopsAndReturnsControlToUser()
    {
        var (db, conn) = await CreateSqliteDbAsync();
        await using var _ = conn;
        await using var __ = db;

        var endpoint = CreateDefaultEndpoint();
        var botA = CreateBot("BotA", endpoint);
        var botB = CreateBot("BotB", endpoint);
        var room = await SeedRoomAsync(db, endpoint, maxConsecutiveTurns: 0, botA, botB);

        var fakeClient = new ScriptedChatClient(
            selectorResponses: [],
            botResponses: new Dictionary<string, Queue<string>>
            {
                ["BotA"] = new(Enumerable.Range(1, 10).Select(i => $"@BotB point {i} from A")),
                ["BotB"] = new(Enumerable.Range(1, 10).Select(i => $"@BotA counterpoint {i} from B"))
            });

        var orchestrator = CreateOrchestrator(db, fakeClient);
        var events = new List<OrchestratorEvent>();

        await foreach (var ev in orchestrator.RunRoomTurnAsync(room.Id, "@BotA discuss with BotB"))
        {
            events.Add(ev);
        }

        Assert.Empty(events.OfType<RunErrorEvent>());
        Assert.Contains(events.OfType<OrchestratorStatusEvent>(), e => e.Status == "ping_pong_detected");
        var finished = Assert.Single(events.OfType<RunFinishedEvent>());
        Assert.Equal("Ping-pong guard stopped bot exchange", finished.Reason);
        Assert.Equal(6, finished.TurnsCompleted);
    }

    [Fact]
    public async Task RunRoomTurnAsync_BotSignalsClosure_FinishesWithoutConsultingSelector()
    {
        var (db, conn) = await CreateSqliteDbAsync();
        await using var _ = conn;
        await using var __ = db;

        var endpoint = CreateDefaultEndpoint();
        var botA = CreateBot("BotA", endpoint);
        var botB = CreateBot("BotB", endpoint);
        var room = await SeedRoomAsync(db, endpoint, maxConsecutiveTurns: 6, botA, botB);

        var fakeClient = new ScriptedChatClient(
            selectorResponses: ["BotA", "BotB"],
            botResponses: new Dictionary<string, Queue<string>>
            {
                ["BotA"] = new(["Chiuso. Niente da aggiungere."]),
                ["BotB"] = new(["Should never speak."])
            });

        var orchestrator = CreateOrchestrator(db, fakeClient);
        var events = new List<OrchestratorEvent>();

        await foreach (var ev in orchestrator.RunRoomTurnAsync(room.Id, "Quick question"))
        {
            events.Add(ev);
        }

        Assert.Empty(events.OfType<RunErrorEvent>());
        Assert.Equal("BotA", Assert.Single(events.OfType<BotMessageStartEvent>()).BotName);
        var finished = Assert.Single(events.OfType<RunFinishedEvent>());
        Assert.Equal("Orchestrator finished", finished.Reason);
        Assert.Equal(1, finished.TurnsCompleted);
    }

    [Fact]
    public async Task RunRoomTurnAsync_ClientDisconnectsWithFullChannel_DetachedRunDrainsAndCompletes()
    {
        var (db, conn) = await CreateSqliteDbAsync();
        await using var _ = conn;
        await using var __ = db;

        var endpoint = CreateDefaultEndpoint();
        var botA = CreateBot("BotA", endpoint);
        var room = await SeedRoomAsync(db, endpoint, 6, botA);

        var registry = new InMemoryRunRegistry();
        // 1000 deltas overflow the 200-slot channel, so the producer blocks once the reader stops.
        var orchestrator = CreateOrchestrator(db, new CharStreamingChatClient(new string('x', 1000)), registry);
        using var clientCts = new CancellationTokenSource();

        await using var enumerator = orchestrator.RunRoomTurnAsync(room.Id, "@BotA flood", clientCts.Token).GetAsyncEnumerator();
        Assert.True(await enumerator.MoveNextAsync());
        await Task.Delay(100);

        await clientCts.CancelAsync();
        Assert.False(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)));

        // Without draining, the producer would block forever on the full channel and never persist.
        for (var i = 0; i < 100 && registry.IsRunActive(room.Id); i++)
        {
            await Task.Delay(50);
        }

        Assert.False(registry.IsRunActive(room.Id));
        var saved = await db.ChatMessages.AsNoTracking().SingleAsync(m => m.ChatRoomId == room.Id && m.Role == "assistant");
        Assert.Equal(1000, saved.Content.Length);
    }

    [Fact]
    public async Task RunRoomTurnAsync_ClientDisconnectsWhileWaitingForApproval_StopLeavesNoOrphanApproval()
    {
        var (db, conn) = await CreateSqliteDbAsync();
        await using var _ = conn;
        await using var __ = db;

        var endpoint = CreateDefaultEndpoint();
        var deployer = CreateBot("Deployer", endpoint, policy: ApprovalPolicy.Always);
        var room = await SeedRoomAsync(db, endpoint, 6, deployer);

        var fakeClient = new ScriptedChatClient(
            selectorResponses: ["Deployer"],
            botResponses: new Dictionary<string, Queue<string>> { ["Deployer"] = new(["Ready."]) });

        var registry = new InMemoryRunRegistry();
        var orchestrator = CreateOrchestrator(db, fakeClient, registry);
        using var clientCts = new CancellationTokenSource();

        await using var enumerator = orchestrator.RunRoomTurnAsync(room.Id, "Deploy", clientCts.Token).GetAsyncEnumerator();
        ApprovalRequiredEvent? approvalEvent = null;
        while (approvalEvent is null && await enumerator.MoveNextAsync())
        {
            approvalEvent = enumerator.Current as ApprovalRequiredEvent;
        }

        Assert.NotNull(approvalEvent);
        await clientCts.CancelAsync();
        Assert.False(await enumerator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)));

        // Detached run keeps the approval resolvable until the user stops the run.
        Assert.True(registry.HasPendingApproval(approvalEvent.ApprovalId));
        Assert.True(orchestrator.CancelRoomRun(room.Id));
        for (var i = 0; i < 100 && registry.IsRunActive(room.Id); i++)
        {
            await Task.Delay(50);
        }

        var approvalInDb = await db.PendingApprovals.AsNoTracking().SingleAsync(a => a.Id == approvalEvent.ApprovalId);
        Assert.Equal("Cancelled", approvalInDb.Status);
        Assert.False(registry.HasPendingApproval(approvalEvent.ApprovalId));
        Assert.False(registry.IsRunActive(room.Id));
    }

    // Mirrors RoomMemoryCompactor.SystemPromptMarker (internal to the API assembly).
    private const string CompactionPromptMarker = "You maintain the compact long-term memory";

    private static async Task<List<MAFBot.Api.Data.ChatMessage>> SeedHistoryAsync(MafBotDbContext db, Guid roomId, int count)
    {
        var start = DateTimeOffset.UtcNow.AddHours(-1);
        var seeded = Enumerable.Range(0, count)
            .Select(i => new MAFBot.Api.Data.ChatMessage
            {
                Id = Guid.NewGuid(),
                ChatRoomId = roomId,
                Role = i % 2 == 0 ? "user" : "assistant",
                SenderName = i % 2 == 0 ? "User" : "BotA",
                Content = $"old message {i:D3}",
                CreatedAt = start.AddSeconds(i)
            })
            .ToList();
        db.ChatMessages.AddRange(seeded);
        await db.SaveChangesAsync();
        return seeded;
    }

    private static string AllText(IEnumerable<Microsoft.Extensions.AI.ChatMessage> messages) =>
        string.Join('\n', messages.Select(m => m.Text));

    [Fact]
    public async Task RunRoomTurnAsync_BacklogOverThreshold_CompactsOldestSliceAndKeepsRecentVerbatim()
    {
        var (db, conn) = await CreateSqliteDbAsync();
        await using var _ = conn;
        await using var __ = db;

        var endpoint = CreateDefaultEndpoint();
        var botA = CreateBot("BotA", endpoint);
        var room = await SeedRoomAsync(db, endpoint, maxConsecutiveTurns: 1, botA);
        var seeded = await SeedHistoryAsync(db, room.Id, 40);

        var fakeClient = new ScriptedChatClient(
            selectorResponses: [],
            botResponses: new Dictionary<string, Queue<string>> { ["BotA"] = new(["Next step."]) },
            compactionResponse: "## Current goal\nShip room memory");
        var orchestrator = CreateOrchestrator(db, fakeClient);
        var events = new List<OrchestratorEvent>();

        await foreach (var ev in orchestrator.RunRoomTurnAsync(room.Id, "@BotA continue"))
        {
            events.Add(ev);
        }

        Assert.Empty(events.OfType<RunErrorEvent>());
        Assert.Contains(events.OfType<OrchestratorStatusEvent>(), e => e.Status == "compacting_memory");
        Assert.Equal(1, fakeClient.CompactionCalls);

        // 40 seeded + 1 user message = 41 uncompacted; all but the newest 12 are folded into memory.
        var saved = await db.ChatRooms.AsNoTracking().SingleAsync(r => r.Id == room.Id);
        Assert.Equal("## Current goal\nShip room memory", saved.MemorySummary);
        var lastCompacted = await db.ChatMessages.AsNoTracking().SingleAsync(m => m.Id == seeded[28].Id);
        Assert.Equal(lastCompacted.CreatedAt, saved.CompactedThroughCreatedAt);
        Assert.NotNull(saved.MemoryUpdatedAt);

        var context = AllText(Assert.Single(fakeClient.StreamingCalls));
        Assert.DoesNotContain("old message 028", context);
        Assert.Contains("old message 029", context);
        Assert.Contains("old message 039", context);
        Assert.Contains("@BotA continue", context);
        Assert.Equal(42, await db.ChatMessages.CountAsync(m => m.ChatRoomId == room.Id));
    }

    [Fact]
    public async Task RunRoomTurnAsync_NextTurn_InjectsMemoryAndSkipsCompactedMessages()
    {
        var (db, conn) = await CreateSqliteDbAsync();
        await using var _ = conn;
        await using var __ = db;

        var endpoint = CreateDefaultEndpoint();
        var botA = CreateBot("BotA", endpoint);
        var room = await SeedRoomAsync(db, endpoint, maxConsecutiveTurns: 1, botA);
        var seeded = await SeedHistoryAsync(db, room.Id, 20);
        room.MemorySummary = "## Current goal\nKeep memory";
        room.CompactedThroughCreatedAt = seeded[9].CreatedAt;
        await db.SaveChangesAsync();

        var fakeClient = new ScriptedChatClient(
            selectorResponses: [],
            botResponses: new Dictionary<string, Queue<string>> { ["BotA"] = new(["Ok."]) },
            compactionResponse: "should not be used");
        var orchestrator = CreateOrchestrator(db, fakeClient);
        var events = new List<OrchestratorEvent>();

        await foreach (var ev in orchestrator.RunRoomTurnAsync(room.Id, "@BotA go on"))
        {
            events.Add(ev);
        }

        Assert.Empty(events.OfType<RunErrorEvent>());
        Assert.DoesNotContain(events.OfType<OrchestratorStatusEvent>(), e => e.Status == "compacting_memory");
        Assert.Equal(0, fakeClient.CompactionCalls);

        var messages = Assert.Single(fakeClient.StreamingCalls);
        Assert.Contains(messages, m =>
            m.Role == ChatRole.System &&
            m.Text == "Compacted room memory (earlier verified context):\n## Current goal\nKeep memory");
        var context = AllText(messages);
        Assert.DoesNotContain("old message 009", context);
        Assert.Contains("old message 010", context);
        Assert.Contains("old message 019", context);
    }

    [Fact]
    public async Task RunRoomTurnAsync_CompactionLlmFails_TurnStillCompletesWithRecentWindow()
    {
        var (db, conn) = await CreateSqliteDbAsync();
        await using var _ = conn;
        await using var __ = db;

        var endpoint = CreateDefaultEndpoint();
        var botA = CreateBot("BotA", endpoint);
        var room = await SeedRoomAsync(db, endpoint, maxConsecutiveTurns: 1, botA);
        await SeedHistoryAsync(db, room.Id, 40);

        var fakeClient = new ScriptedChatClient(
            selectorResponses: [],
            botResponses: new Dictionary<string, Queue<string>> { ["BotA"] = new(["Still answering."]) },
            compactionResponse: null);
        var orchestrator = CreateOrchestrator(db, fakeClient);
        var events = new List<OrchestratorEvent>();

        await foreach (var ev in orchestrator.RunRoomTurnAsync(room.Id, "@BotA help"))
        {
            events.Add(ev);
        }

        Assert.Equal(1, fakeClient.CompactionCalls);
        Assert.Empty(events.OfType<RunErrorEvent>());
        Assert.Equal("Still answering.", Assert.Single(events.OfType<BotMessageEndEvent>()).Content);
        Assert.Single(events.OfType<RunFinishedEvent>());

        var saved = await db.ChatRooms.AsNoTracking().SingleAsync(r => r.Id == room.Id);
        Assert.Equal(string.Empty, saved.MemorySummary);
        Assert.Null(saved.CompactedThroughCreatedAt);
        Assert.Contains("@BotA help", AllText(Assert.Single(fakeClient.StreamingCalls)));
    }

    private sealed class CharStreamingChatClient(string text) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<Microsoft.Extensions.AI.ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new ChatResponse(new Microsoft.Extensions.AI.ChatMessage(ChatRole.Assistant, "DONE")));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<Microsoft.Extensions.AI.ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (var c in text)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return new ChatResponseUpdate(ChatRole.Assistant, c.ToString());
                await Task.Yield();
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class StubLlmClientFactory(IChatClient chatClient) : ILlmClientFactory
    {
        public IChatClient CreateClient(LlmEndpoint endpoint) => chatClient;
    }

    private sealed class ScriptedChatClient(
        IEnumerable<string> selectorResponses,
        Dictionary<string, Queue<string>>? botResponses = null,
        Dictionary<string, Queue<FunctionCallContent>>? botToolCalls = null,
        string? compactionResponse = null) : IChatClient
    {
        private readonly Queue<string> _selectorQueue = new(selectorResponses);
        private readonly Dictionary<string, Queue<string>> _botResponses = botResponses ?? [];
        private readonly Dictionary<string, Queue<FunctionCallContent>> _botToolCalls = botToolCalls ?? [];

        /// <summary>Messages passed to each bot streaming call.</summary>
        public List<List<Microsoft.Extensions.AI.ChatMessage>> StreamingCalls { get; } = [];

        public int CompactionCalls { get; private set; }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<Microsoft.Extensions.AI.ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (messages.Any(m => m.Role == ChatRole.System && m.Text.StartsWith(CompactionPromptMarker, StringComparison.Ordinal)))
            {
                CompactionCalls++;
                return compactionResponse is null
                    ? throw new InvalidOperationException("Compaction LLM failure")
                    : Task.FromResult(new ChatResponse(new Microsoft.Extensions.AI.ChatMessage(ChatRole.Assistant, compactionResponse)));
            }

            var next = _selectorQueue.Count > 0 ? _selectorQueue.Dequeue() : "DONE";
            return Task.FromResult(new ChatResponse(new Microsoft.Extensions.AI.ChatMessage(ChatRole.Assistant, next)));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<Microsoft.Extensions.AI.ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            StreamingCalls.Add(messages.ToList());
            var botName = ExtractBotName(options?.Instructions);

            if (botName != null && _botToolCalls.TryGetValue(botName, out var toolQueue) && toolQueue.Count > 0)
            {
                var call = toolQueue.Dequeue();
                yield return new ChatResponseUpdate(ChatRole.Assistant, [call]);
                yield break;
            }

            var text = "ok";
            if (botName != null && _botResponses.TryGetValue(botName, out var textQueue) && textQueue.Count > 0)
            {
                text = textQueue.Dequeue();
            }

            yield return new ChatResponseUpdate(ChatRole.Assistant, text);
            await Task.CompletedTask;
        }

        private static string? ExtractBotName(string? instructions)
        {
            if (string.IsNullOrWhiteSpace(instructions))
            {
                return null;
            }

            const string prefix = "You are ";
            var idx = instructions.IndexOf(prefix, StringComparison.Ordinal);
            if (idx < 0)
            {
                return null;
            }

            var rest = instructions[(idx + prefix.Length)..];
            var dotIdx = rest.IndexOf('.');
            return dotIdx > 0 ? rest[..dotIdx].Trim() : rest.Trim();
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class SlowStreamingChatClient(TaskCompletionSource streamingStarted) : IChatClient
    {
        public bool WasCancelled { get; private set; }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<Microsoft.Extensions.AI.ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new ChatResponse(new Microsoft.Extensions.AI.ChatMessage(ChatRole.Assistant, "DONE")));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<Microsoft.Extensions.AI.ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            streamingStarted.TrySetResult();
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken);
            }
            catch (OperationCanceledException)
            {
                WasCancelled = true;
                throw;
            }

            yield return new ChatResponseUpdate(ChatRole.Assistant, "never reached");
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class ThrowingChatClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<Microsoft.Extensions.AI.ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("LLM failure");

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<Microsoft.Extensions.AI.ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("LLM failure");

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
