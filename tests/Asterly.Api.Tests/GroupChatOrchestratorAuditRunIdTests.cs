using Asterly.Api.Data;
using Asterly.Api.Orchestration;
using Microsoft.EntityFrameworkCore;

namespace Asterly.Api.Tests;

/// <summary>Every audit entry written during a run carries that run's id (the AG-UI runId).</summary>
public partial class GroupChatOrchestratorTests
{
    [Fact]
    public async Task RunRoomTurnAsync_ToolCallAndLimitAudits_CarryTheRunId()
    {
        var (db, conn) = await CreateSqliteDbAsync();
        await using var _ = conn;
        await using var __ = db;
        var endpoint = CreateDefaultEndpoint();
        var room = await SeedRoomAsync(db, endpoint, 1, CreateBot("BotA", endpoint));
        db.PluginRegistryEntries.Add(new PluginRegistryEntry
        {
            Id = Guid.NewGuid(),
            Name = "writer",
            Kind = CountingWriteToolProvider.PluginKind,
            IsEnabled = true,
            ConfigJson = "{}"
        });
        room.PluginBindingsJson = """["writer"]""";
        await db.SaveChangesAsync();
        var client = new FlakyChatClient(
            FlakyChatClient.ToolCall("call-1", CountingWriteToolProvider.ToolName),
            FlakyChatClient.Text("Done."));
        var orchestrator = CreateOrchestrator(db, client, pluginProviders: [new CountingWriteToolProvider()], configuration: ResilienceConfig());

        var events = new List<OrchestratorEvent>();
        await foreach (var ev in orchestrator.RunRoomTurnAsync(room.Id, "@BotA create the issue"))
        {
            events.Add(ev);
        }

        var runId = Assert.Single(events.OfType<RunStartedEvent>()).UserMessageId;
        var audits = await db.AuditEntries.AsNoTracking().ToListAsync();
        Assert.Equal(runId, Assert.Single(audits, a => a.Action == "tool.call").RunId);
        Assert.Equal(runId, Assert.Single(audits, a => a.Action == "run.limit_reached").RunId);
    }

    [Theory]
    [InlineData(true, "approval.resolved")]
    [InlineData(false, "approval.cancelled")]
    public async Task RunRoomTurnAsync_ApprovalAudits_CarryTheRunId(bool resolve, string expectedAction)
    {
        var (db, conn) = await CreateSqliteDbAsync();
        await using var _ = conn;
        await using var __ = db;
        var endpoint = CreateDefaultEndpoint();
        var room = await SeedRoomAsync(db, endpoint, 1, CreateBot("Deployer", endpoint, policy: ApprovalPolicy.Always));
        var registry = new InMemoryRunRegistry();
        var orchestrator = CreateOrchestrator(db, new FlakyChatClient(FlakyChatClient.Text("Deploying.")), registry, configuration: ResilienceConfig());

        var events = new List<OrchestratorEvent>();
        await foreach (var ev in orchestrator.RunRoomTurnAsync(room.Id, "@Deployer ship it"))
        {
            events.Add(ev);
            if (ev is ApprovalRequiredEvent approval)
            {
                if (resolve)
                {
                    Assert.True(await orchestrator.ResolveApprovalAsync(approval.ApprovalId, true, "ok"));
                }
                else
                {
                    Assert.True(orchestrator.CancelRoomRun(room.Id));
                }
            }
        }

        var runId = Assert.Single(events.OfType<RunStartedEvent>()).UserMessageId;
        var entry = await db.AuditEntries.AsNoTracking().SingleAsync(a => a.Action == expectedAction);
        Assert.Equal(runId, entry.RunId);
    }

    [Fact]
    public async Task RunRoomTurnAsync_ExpiredApprovalAudit_CarriesTheRunId()
    {
        var (db, conn) = await CreateSqliteDbAsync();
        await using var _ = conn;
        await using var __ = db;
        var endpoint = CreateDefaultEndpoint();
        var room = await SeedRoomAsync(db, endpoint, 1, CreateBot("Deployer", endpoint, policy: ApprovalPolicy.Always));
        var orchestrator = CreateOrchestrator(db, new FlakyChatClient(FlakyChatClient.Text("Deploying.")), configuration: ShortApprovalTimeout());

        var events = new List<OrchestratorEvent>();
        await foreach (var ev in orchestrator.RunRoomTurnAsync(room.Id, "@Deployer ship it"))
        {
            events.Add(ev);
        }

        var runId = Assert.Single(events.OfType<RunStartedEvent>()).UserMessageId;
        Assert.Equal(runId, (await db.AuditEntries.AsNoTracking().SingleAsync(a => a.Action == "approval.expired")).RunId);
    }

    [Fact]
    public void RunRegistry_ExposesTheActiveRunIdOnlyWhileTheRunIsActive()
    {
        var registry = new InMemoryRunRegistry();
        var roomId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        Assert.Null(registry.ActiveRunId(roomId));

        var cts = registry.TryRegisterRun(roomId, replace: false, runId);
        Assert.NotNull(cts);
        Assert.Equal(runId, registry.ActiveRunId(roomId));

        registry.CompleteRun(roomId, cts);
        Assert.Null(registry.ActiveRunId(roomId));
    }
}
