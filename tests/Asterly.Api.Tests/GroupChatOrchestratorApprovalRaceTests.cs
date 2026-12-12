using Asterly.Api.Data;
using Asterly.Api.Orchestration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Asterly.Api.Tests;

/// <summary>#291: only the resolve that wins the waiter may be persisted and audited.</summary>
public partial class GroupChatOrchestratorTests
{
    [Fact]
    public async Task ResolveApprovalAsync_ConcurrentApproveAndReject_AppliesAndAuditsExactlyOne()
    {
        // A file database: each scope needs its own connection for two resolves to really overlap.
        var path = Path.Combine(Path.GetTempPath(), $"mafbot-approval-race-{Guid.NewGuid():N}.db");
        var options = new DbContextOptionsBuilder<AsterlyDbContext>().UseSqlite($"Data Source={path};Default Timeout=30").Options;
        await using var db = new AsterlyDbContext(options);
        await db.Database.EnsureCreatedAsync();
        var endpoint = CreateDefaultEndpoint();
        var room = await SeedRoomAsync(db, endpoint, 1, CreateBot("Deployer", endpoint));
        var registry = new InMemoryRunRegistry();
        var orchestrator = CreateOrchestrator(db, new FlakyChatClient(FlakyChatClient.Text("x")), registry, configuration: ResilienceConfig(),
            configureServices: services => services.AddScoped(_ => new AsterlyDbContext(options)));

        for (var i = 0; i < 25; i++)
        {
            var approval = new PendingApproval { Id = Guid.NewGuid(), ChatRoomId = room.Id, BotName = "Deployer", Title = $"t{i}", Status = "Pending" };
            db.PendingApprovals.Add(approval);
            await db.SaveChangesAsync();
            var waiter = registry.RegisterApproval(approval.Id);

            var results = await Task.WhenAll(
                Task.Run(() => orchestrator.ResolveApprovalAsync(approval.Id, true, "yes")),
                Task.Run(() => orchestrator.ResolveApprovalAsync(approval.Id, false, "no")));

            Assert.Single(results, r => r);
            var applied = await waiter.Task;
            var audits = await db.AuditEntries.AsNoTracking().Where(a => a.Action == "approval.resolved" && a.Target == $"t{i}").ToListAsync();
            Assert.Single(audits);
            Assert.Equal(applied.Approved ? "Approved" : "Rejected", audits[0].Outcome);
            Assert.Equal(audits[0].Outcome, (await db.PendingApprovals.AsNoTracking().SingleAsync(a => a.Id == approval.Id)).Status);
        }

        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        File.Delete(path);
    }
}
