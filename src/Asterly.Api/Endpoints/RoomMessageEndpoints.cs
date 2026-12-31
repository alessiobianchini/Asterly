using Asterly.Api.Data;
using Asterly.Api.Orchestration;
using Microsoft.EntityFrameworkCore;

namespace Asterly.Api.Endpoints;

/// <summary>
/// A room's message history: reading it, with optional paging, and clearing it. Split out of
/// <see cref="RoomsEndpoints"/> as part of issue 988; behaviour unchanged.
/// </summary>
internal static class RoomMessageEndpoints
{
    private const int MaxMessagePageSize = 1000;

    public static void MapRoomMessageEndpoints(this IEndpointRouteBuilder group)
    {
        group.MapGet("/{id:guid}/messages", async (Guid id, int? limit, string? before, AsterlyDbContext db, CancellationToken ct) =>
        {
            // Optional paging (#305): the newest `limit` messages, optionally only those older than `before`, oldest first.
            // Without `limit` the whole history is returned, as before.
            if (limit is < 1)
            {
                return Results.BadRequest(new { error = "limit must be at least 1." });
            }

            DateTimeOffset? beforeInstant = null;
            if (before is not null)
            {
                if (!DateTimeOffset.TryParse(before, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var parsedBefore))
                {
                    return Results.BadRequest(new { error = "before must be an ISO 8601 timestamp." });
                }

                beforeInstant = parsedBefore;
            }

            var roomExists = await db.ChatRooms.AnyAsync(r => r.Id == id, ct);
            if (!roomExists)
            {
                return Results.NotFound();
            }

            var query = db.ChatMessages.AsNoTracking().Where(m => m.ChatRoomId == id);
            if (beforeInstant is { } cursor)
            {
                query = query.Where(m => m.CreatedAt < cursor);
            }

            if (limit is { } pageSize)
            {
                query = query.OrderByDescending(m => m.CreatedAt).Take(Math.Min(pageSize, MaxMessagePageSize));
            }

            var messages = await query
                .OrderBy(m => m.CreatedAt)
                .Select(m => new RoomsEndpoints.ChatMessageResponse(
                    m.Id,
                    m.ChatRoomId,
                    m.Role,
                    m.BotDefinitionId,
                    m.SenderName,
                    m.Content,
                    m.ToolCallsJson,
                    m.CreatedAt))
                .ToListAsync(ct);

            return Results.Ok(messages);
        });

        group.MapDelete("/{id:guid}/messages", async (
            Guid id,
            AsterlyDbContext db,
            InMemoryRunRegistry runRegistry,
            HttpContext httpContext,
            CancellationToken ct) =>
        {
            var room = await db.ChatRooms.FirstOrDefaultAsync(r => r.Id == id, ct);
            if (room is null)
            {
                return Results.NotFound();
            }

            var backupCopyNames = await RoomsEndpoints.ReadBackupCopyNamesAsync(httpContext, ct);
            if (backupCopyNames is null)
            {
                return Results.BadRequest(new { error = "The backup copy list is not a valid JSON array of file names." });
            }

            // Cancel first and wait: the run's own cleanup would otherwise race the deletion below.
            var cancelledRunId = await RoomsEndpoints.CancelActiveRunAndWaitAsync(runRegistry, id, ct);
            var messages = await db.ChatMessages.Where(m => m.ChatRoomId == id).ToListAsync(ct);
            var approvals = await db.PendingApprovals.Where(a => a.ChatRoomId == id).ToListAsync(ct);
            db.ChatMessages.RemoveRange(messages);
            db.PendingApprovals.RemoveRange(approvals);
            db.RoomMemoryChunks.RemoveRange(await db.RoomMemoryChunks.Where(c => c.ChatRoomId == id).ToListAsync(ct));
            room.MemorySummary = string.Empty;
            room.CompactedThroughCreatedAt = null;
            room.MemoryUpdatedAt = null;
            db.AuditEntries.Add(AuditLog.Create(
                "room.history.cleared",
                id,
                botName: null,
                target: room.Name,
                outcome: cancelledRunId is null ? "cleared" : "cancelled_active_run",
                detail: $"Cleared {messages.Count} messages and {approvals.Count} approvals and reset room memory.",
                clientIp: httpContext.Connection.RemoteIpAddress?.ToString(),
                runId: cancelledRunId));
            await db.SaveChangesAsync(ct);
            var backupCopiesKept = await RoomsEndpoints.EraseAfterDeleteAsync(db, id, room.Name, backupCopyNames, httpContext, ct);
            // Same contract as the room delete (#1071): 204 when nothing survived, 200 with the count when something did.
            return backupCopiesKept > 0 ? Results.Ok(new { backupCopiesKept }) : Results.NoContent();
        });
    }
}
