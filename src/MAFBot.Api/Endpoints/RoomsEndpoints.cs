using System.Text.Json;
using MAFBot.Api.Data;
using MAFBot.Api.Orchestration;
using Microsoft.EntityFrameworkCore;

namespace MAFBot.Api.Endpoints;

/// <summary>
/// Minimal API endpoints for chat rooms, room bot assignments, message history, and pending approvals.
/// </summary>
public static class RoomsEndpoints
{
    public static IEndpointRouteBuilder MapRoomsEndpoints(this IEndpointRouteBuilder routes)
    {
        var group = routes.MapGroup("/api/rooms");

        group.MapGet("/", async (MafBotDbContext db, CancellationToken ct) =>
        {
            var rooms = await db.ChatRooms
                .AsNoTracking()
                .Include(r => r.RoomBots)
                .ThenInclude(rb => rb.BotDefinition)
                .OrderBy(r => r.CreatedAt)
                .ThenBy(r => r.Name)
                .ToListAsync(ct);

            return Results.Ok(rooms.Select(ToResponse).ToList());
        });

        group.MapGet("/{id:guid}", async (Guid id, MafBotDbContext db, CancellationToken ct) =>
        {
            var room = await LoadRoomWithBotsAsync(db, id, asNoTracking: true, ct);
            return room is null ? Results.NotFound() : Results.Ok(ToResponse(room));
        });

        group.MapPost("/", async (RoomUpsertRequest request, MafBotDbContext db, CancellationToken ct) =>
        {
            var validationError = ValidateRoomRequest(request);
            if (validationError is not null)
            {
                return validationError;
            }

            var distinctBotIds = request.BotIds?.Distinct().ToList() ?? [];
            if (distinctBotIds.Count > 0)
            {
                var existingCount = await db.Bots.CountAsync(b => distinctBotIds.Contains(b.Id), ct);
                if (existingCount != distinctBotIds.Count)
                {
                    return Results.BadRequest(new { error = "One or more specified bot IDs do not exist." });
                }
            }

            if (!TryNormalizePluginBindingsJson(request.PluginBindingsJson, out var normalizedPluginsJson, out var pluginError))
            {
                return Results.BadRequest(new { error = pluginError });
            }

            var room = new ChatRoom
            {
                Id = Guid.NewGuid(),
                Name = request.Name.Trim(),
                MaxConsecutiveTurns = request.MaxConsecutiveTurns ?? 6,
                PluginBindingsJson = normalizedPluginsJson
            };

            for (var i = 0; i < distinctBotIds.Count; i++)
            {
                room.RoomBots.Add(new RoomBot
                {
                    ChatRoomId = room.Id,
                    BotDefinitionId = distinctBotIds[i],
                    DisplayOrder = i
                });
            }

            db.ChatRooms.Add(room);
            await db.SaveChangesAsync(ct);

            var created = await LoadRoomWithBotsAsync(db, room.Id, asNoTracking: true, ct);
            return Results.Created($"/api/rooms/{room.Id}", ToResponse(created!));
        });

        group.MapPost("/direct/{botId:guid}", async (Guid botId, MafBotDbContext db, CancellationToken ct) =>
        {
            var bot = await db.Bots.AsNoTracking().FirstOrDefaultAsync(b => b.Id == botId, ct);
            if (bot is null)
            {
                return Results.NotFound(new { error = $"Bot '{botId}' was not found." });
            }

            var existing = await db.ChatRooms
                .AsNoTracking()
                .Include(r => r.RoomBots)
                .ThenInclude(rb => rb.BotDefinition)
                .FirstOrDefaultAsync(r => r.IsDirect && r.DirectBotId == botId, ct);

            if (existing is not null)
            {
                return Results.Ok(ToResponse(existing));
            }

            var room = new ChatRoom
            {
                Id = Guid.NewGuid(),
                Name = bot.Name,
                MaxConsecutiveTurns = 1,
                IsDirect = true,
                DirectBotId = bot.Id
            };
            room.RoomBots.Add(new RoomBot
            {
                ChatRoomId = room.Id,
                BotDefinitionId = bot.Id,
                DisplayOrder = 0
            });

            db.ChatRooms.Add(room);
            await db.SaveChangesAsync(ct);

            var created = await LoadRoomWithBotsAsync(db, room.Id, asNoTracking: true, ct);
            return Results.Created($"/api/rooms/{room.Id}", ToResponse(created!));
        });

        group.MapPut("/{id:guid}", async (Guid id, RoomUpsertRequest request, MafBotDbContext db, CancellationToken ct) =>
        {
            var room = await LoadRoomWithBotsAsync(db, id, asNoTracking: false, ct);
            if (room is null)
            {
                return Results.NotFound();
            }

            var validationError = ValidateRoomRequest(request);
            if (validationError is not null)
            {
                return validationError;
            }

            room.Name = request.Name.Trim();
            if (request.MaxConsecutiveTurns.HasValue)
            {
                room.MaxConsecutiveTurns = request.MaxConsecutiveTurns.Value;
            }
            if (request.PluginBindingsJson is not null)
            {
                if (!TryNormalizePluginBindingsJson(request.PluginBindingsJson, out var normalizedPluginsJson, out var pluginError))
                {
                    return Results.BadRequest(new { error = pluginError });
                }
                room.PluginBindingsJson = normalizedPluginsJson;
            }

            await db.SaveChangesAsync(ct);
            return Results.Ok(ToResponse(room));
        });

        group.MapPut("/{id:guid}/plugins", async (
            Guid id,
            UpdateRoomPluginsRequest request,
            MafBotDbContext db,
            CancellationToken ct) =>
        {
            var room = await LoadRoomWithBotsAsync(db, id, asNoTracking: false, ct);
            if (room is null)
            {
                return Results.NotFound();
            }

            var distinctPlugins = (request.PluginIds ?? [])
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Select(p => p.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            room.PluginBindingsJson = JsonSerializer.Serialize(distinctPlugins);
            await db.SaveChangesAsync(ct);

            return Results.Ok(ToResponse(room));
        });

        group.MapDelete("/{id:guid}", async (Guid id, MafBotDbContext db, InMemoryRunRegistry runRegistry, CancellationToken ct) =>
        {
            runRegistry.CancelRun(id);
            var room = await db.ChatRooms.FirstOrDefaultAsync(r => r.Id == id, ct);
            if (room is null)
            {
                return Results.NotFound();
            }

            db.ChatRooms.Remove(room);
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        });

        group.MapPut("/{id:guid}/bots", async (
            Guid id,
            UpdateRoomBotsRequest request,
            MafBotDbContext db,
            CancellationToken ct) =>
        {
            var room = await db.ChatRooms
                .Include(r => r.RoomBots)
                .FirstOrDefaultAsync(r => r.Id == id, ct);

            if (room is null)
            {
                return Results.NotFound();
            }

            if (request.BotIds is null)
            {
                return Results.BadRequest(new { error = "botIds is required." });
            }

            var orderedDistinctIds = request.BotIds.Distinct().ToList();
            if (orderedDistinctIds.Count > 0)
            {
                var foundCount = await db.Bots.CountAsync(b => orderedDistinctIds.Contains(b.Id), ct);
                if (foundCount != orderedDistinctIds.Count)
                {
                    return Results.BadRequest(new { error = "One or more specified bot IDs do not exist." });
                }
            }

            var existingByBotId = room.RoomBots.ToDictionary(rb => rb.BotDefinitionId);
            var targetSet = orderedDistinctIds.ToHashSet();

            var toRemove = room.RoomBots.Where(rb => !targetSet.Contains(rb.BotDefinitionId)).ToList();
            if (toRemove.Count > 0)
            {
                db.RoomBots.RemoveRange(toRemove);
            }

            for (var i = 0; i < orderedDistinctIds.Count; i++)
            {
                var botId = orderedDistinctIds[i];
                if (existingByBotId.TryGetValue(botId, out var existing))
                {
                    existing.DisplayOrder = i;
                }
                else
                {
                    db.RoomBots.Add(new RoomBot
                    {
                        ChatRoomId = room.Id,
                        BotDefinitionId = botId,
                        DisplayOrder = i
                    });
                }
            }

            await db.SaveChangesAsync(ct);

            var updated = await LoadRoomWithBotsAsync(db, id, asNoTracking: true, ct);
            return Results.Ok(ToResponse(updated!));
        });

        group.MapGet("/{id:guid}/messages", async (Guid id, MafBotDbContext db, CancellationToken ct) =>
        {
            var roomExists = await db.ChatRooms.AnyAsync(r => r.Id == id, ct);
            if (!roomExists)
            {
                return Results.NotFound();
            }

            var messages = await db.ChatMessages
                .AsNoTracking()
                .Where(m => m.ChatRoomId == id)
                .OrderBy(m => m.CreatedAt)
                .Select(m => new ChatMessageResponse(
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

        group.MapDelete("/{id:guid}/messages", async (Guid id, MafBotDbContext db, InMemoryRunRegistry runRegistry, CancellationToken ct) =>
        {
            runRegistry.CancelRun(id);
            var roomExists = await db.ChatRooms.AnyAsync(r => r.Id == id, ct);
            if (!roomExists)
            {
                return Results.NotFound();
            }

            var messages = await db.ChatMessages.Where(m => m.ChatRoomId == id).ToListAsync(ct);
            var approvals = await db.PendingApprovals.Where(a => a.ChatRoomId == id).ToListAsync(ct);
            db.ChatMessages.RemoveRange(messages);
            db.PendingApprovals.RemoveRange(approvals);
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        });

        group.MapGet("/{id:guid}/approvals", async (
            Guid id,
            string? status,
            MafBotDbContext db,
            CancellationToken ct) =>
        {
            var roomExists = await db.ChatRooms.AnyAsync(r => r.Id == id, ct);
            if (!roomExists)
            {
                return Results.NotFound();
            }

            var query = db.PendingApprovals
                .AsNoTracking()
                .Where(a => a.ChatRoomId == id);

            if (!string.IsNullOrWhiteSpace(status))
            {
                var normalizedStatus = status.Trim();
                query = query.Where(a => a.Status == normalizedStatus);
            }

            var approvals = await query
                .OrderBy(a => a.CreatedAt)
                .Select(a => new PendingApprovalResponse(
                    a.Id,
                    a.ChatRoomId,
                    a.BotDefinitionId,
                    a.BotName,
                    a.Title,
                    a.Rationale,
                    a.Impact,
                    a.Status,
                    a.Comment,
                    a.CreatedAt,
                    a.ResolvedAt))
                .ToListAsync(ct);

            return Results.Ok(approvals);
        });

        return routes;
    }

    private static IResult? ValidateRoomRequest(RoomUpsertRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Name))
        {
            return Results.BadRequest(new { error = "Room name is required." });
        }

        if (request.MaxConsecutiveTurns is <= 0 or > 20)
        {
            return Results.BadRequest(new { error = "MaxConsecutiveTurns must be between 1 and 20." });
        }

        return null;
    }

    private static Task<ChatRoom?> LoadRoomWithBotsAsync(
        MafBotDbContext db,
        Guid roomId,
        bool asNoTracking,
        CancellationToken ct)
    {
        var query = db.ChatRooms
            .Include(r => r.RoomBots)
            .ThenInclude(rb => rb.BotDefinition)
            .AsQueryable();

        if (asNoTracking)
        {
            query = query.AsNoTracking();
        }

        return query.FirstOrDefaultAsync(r => r.Id == roomId, ct);
    }

    private static bool TryNormalizePluginBindingsJson(
        string? raw,
        out string normalizedJson,
        out string? error)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            normalizedJson = "[]";
            error = null;
            return true;
        }

        try
        {
            var items = JsonSerializer.Deserialize<List<string>>(raw);
            if (items is null)
            {
                normalizedJson = "[]";
                error = "PluginBindingsJson must be a JSON array of strings.";
                return false;
            }

            var distinct = items
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Select(x => x.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            normalizedJson = JsonSerializer.Serialize(distinct);
            error = null;
            return true;
        }
        catch (JsonException)
        {
            normalizedJson = "[]";
            error = "PluginBindingsJson must be a valid JSON array of strings.";
            return false;
        }
    }

    private static RoomResponse ToResponse(ChatRoom room) => new(
        room.Id,
        room.Name,
        room.MaxConsecutiveTurns,
        room.PluginBindingsJson,
        room.IsDirect,
        room.DirectBotId,
        room.CreatedAt,
        room.RoomBots
            .OrderBy(rb => rb.DisplayOrder)
            .Select(rb => new RoomBotSummary(
                rb.BotDefinitionId,
                rb.BotDefinition.Name,
                rb.BotDefinition.RoleDescription,
                rb.BotDefinition.AvatarIcon,
                rb.BotDefinition.AvatarColor,
                rb.BotDefinition.IsEnabled,
                rb.DisplayOrder))
            .ToList());

    public sealed record RoomUpsertRequest(
        string Name,
        int? MaxConsecutiveTurns,
        IReadOnlyList<Guid>? BotIds,
        string? PluginBindingsJson = null);

    public sealed record UpdateRoomBotsRequest(IReadOnlyList<Guid> BotIds);

    public sealed record UpdateRoomPluginsRequest(IReadOnlyList<string> PluginIds);

    public sealed record RoomBotSummary(
        Guid Id,
        string Name,
        string RoleDescription,
        string AvatarIcon,
        string AvatarColor,
        bool IsEnabled,
        int DisplayOrder);

    public sealed record RoomResponse(
        Guid Id,
        string Name,
        int MaxConsecutiveTurns,
        string PluginBindingsJson,
        bool IsDirect,
        Guid? DirectBotId,
        DateTimeOffset CreatedAt,
        IReadOnlyList<RoomBotSummary> Bots);

    public sealed record ChatMessageResponse(
        Guid Id,
        Guid ChatRoomId,
        string Role,
        Guid? BotDefinitionId,
        string SenderName,
        string Content,
        string ToolCallsJson,
        DateTimeOffset CreatedAt);

    public sealed record PendingApprovalResponse(
        Guid Id,
        Guid ChatRoomId,
        Guid? BotDefinitionId,
        string BotName,
        string Title,
        string Rationale,
        string Impact,
        string Status,
        string? Comment,
        DateTimeOffset CreatedAt,
        DateTimeOffset? ResolvedAt);
}
