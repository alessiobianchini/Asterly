using Asterly.Api.Data;
using Asterly.Api.Orchestration;
using Microsoft.EntityFrameworkCore;

namespace Asterly.Api.Tests;

/// <summary>Approval decisions record the device credential that made them (issue 1007).</summary>
public partial class GroupChatOrchestratorTests
{
    [Theory]
    [InlineData("Marco's phone")]
    [InlineData(null)]
    public async Task ResolveApprovalAsync_RecordsTheResolverOnTheApprovalAndTheAuditEntry(string? device)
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
        var orchestrator = CreateOrchestrator(db, fakeClient);

        await using var enumerator = orchestrator.RunRoomTurnAsync(room.Id, "Deploy").GetAsyncEnumerator();
        ApprovalRequiredEvent? approvalEvent = null;
        while (approvalEvent is null && await enumerator.MoveNextAsync())
        {
            approvalEvent = enumerator.Current as ApprovalRequiredEvent;
        }

        Assert.NotNull(approvalEvent);
        Assert.True(await orchestrator.ResolveApprovalAsync(approvalEvent.ApprovalId, true, "ok", device));
        while (await enumerator.MoveNextAsync())
        {
        }

        Assert.Equal(device, (await db.PendingApprovals.AsNoTracking().SingleAsync(a => a.Id == approvalEvent.ApprovalId)).ResolvedByDevice);
        Assert.Equal(device, (await db.AuditEntries.AsNoTracking().SingleAsync(a => a.Action == "approval.resolved")).DeviceLabel);
    }
}
