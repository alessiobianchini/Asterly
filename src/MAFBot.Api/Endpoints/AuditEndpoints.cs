using MAFBot.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace MAFBot.Api.Endpoints;

/// <summary>
/// Read-only access to the append-only audit log (approval decisions and tool executions).
/// </summary>
public static class AuditEndpoints
{
    private const int DefaultLimit = 200;
    private const int MaxLimit = 1000;

    public static IEndpointRouteBuilder MapAuditEndpoints(this IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/audit", async (Guid? roomId, Guid? runId, int? limit, MafBotDbContext db, CancellationToken ct) =>
        {
            var query = db.AuditEntries.AsNoTracking();
            if (roomId is { } id)
            {
                query = query.Where(a => a.ChatRoomId == id);
            }

            if (runId is { } run)
            {
                query = query.Where(a => a.RunId == run);
            }

            var entries = await query
                .OrderByDescending(a => a.CreatedAt)
                .Take(Math.Clamp(limit ?? DefaultLimit, 1, MaxLimit))
                .Select(a => new AuditEntryResponse(
                    a.Id,
                    a.CreatedAt,
                    a.Action,
                    a.ChatRoomId,
                    a.RunId,
                    a.BotName,
                    a.Target,
                    a.Outcome,
                    a.Detail,
                    a.Actor,
                    a.OsUser,
                    a.ClientIp))
                .ToListAsync(ct);

            return Results.Ok(entries);
        });

        return routes;
    }

    public sealed record AuditEntryResponse(
        Guid Id,
        DateTimeOffset CreatedAt,
        string Action,
        Guid? ChatRoomId,
        Guid? RunId,
        string? BotName,
        string Target,
        string Outcome,
        string Detail,
        string? Actor,
        string? OsUser,
        string? ClientIp);
}
