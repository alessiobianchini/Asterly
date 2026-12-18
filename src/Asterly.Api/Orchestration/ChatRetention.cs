using Asterly.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Asterly.Api.Orchestration;

/// <summary>
/// The chat half of retention (#597). The deletion itself lives in <see cref="DatabaseMaintenance"/>; this class
/// answers the one question that needs the live process: which rooms cannot be touched right now.
/// </summary>
public static class ChatRetention
{
    /// <summary>
    /// Rooms that hold history older than <paramref name="cutoff"/> and are running a turn right now. A run reads
    /// its transcript from the database while it goes, so deleting under it would change the prompt mid-run.
    /// </summary>
    public static async Task<List<Guid>> BusyRoomsAsync(AsterlyDbContext db, DateTimeOffset cutoff, InMemoryRunRegistry runRegistry, CancellationToken ct)
    {
        var rooms = await db.ChatMessages
            .Where(m => m.CreatedAt < cutoff)
            .Select(m => m.ChatRoomId)
            .Distinct()
            .ToListAsync(ct);

        return rooms.Where(runRegistry.IsRunActive).ToList();
    }
}

/// <summary>
/// Applies <c>Chat:RetentionDays</c> (default 0 = keep forever) once a day. Kept separate from
/// <see cref="AuditRetentionService"/> on purpose: that one returns early when audit retention is off, and an
/// unrelated setting must not disable chat retention.
/// </summary>
internal sealed class ChatRetentionService(
    IServiceScopeFactory scopeFactory,
    IConfiguration configuration,
    TimeProvider timeProvider,
    InMemoryRunRegistry runRegistry,
    ILogger<ChatRetentionService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var retentionDays = configuration.GetValue("Chat:RetentionDays", DatabaseMaintenance.DefaultChatRetentionDays);
        if (retentionDays <= 0)
        {
            return;
        }

        using var timer = new PeriodicTimer(TimeSpan.FromDays(1), timeProvider);
        do
        {
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();

                // One clock read: the cutoff used to find the rooms and the one used to delete must agree.
                var now = timeProvider.GetUtcNow();
                var cutoff = now.AddDays(-retentionDays);
                var result = await runRegistry.WithRunRegistrationBarrierAsync(async ct =>
                {
                    var busy = await ChatRetention.BusyRoomsAsync(db, cutoff, runRegistry, ct);
                    return await DatabaseMaintenance.PurgeChatAsync(db, retentionDays, now, busy, ct);
                }, stoppingToken);
                if (result.MessagesDeleted > 0 || result.ChunksDeleted > 0)
                {
                    logger.LogInformation(
                        "Chat retention removed {Messages} messages and {Chunks} memory chunks older than {Days} days; {Skipped} rooms with an active run were skipped.",
                        result.MessagesDeleted, result.ChunksDeleted, retentionDays, result.RoomsSkipped);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Chat retention failed; will retry tomorrow.");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
