using System.Text.Json;
using Asterly.Api.Data;
using Asterly.Api.Orchestration;
using Asterly.Api.Plugins;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Primitives;

namespace Asterly.Api.Endpoints;

/// <summary>
/// Minimal API endpoints for chat rooms, room bot assignments, message history, and pending approvals.
/// </summary>
public static class RoomsEndpoints
{
    private const int MaxMessagePageSize = 1000;

    public static IEndpointRouteBuilder MapRoomsEndpoints(this IEndpointRouteBuilder routes)
    {
        var group = routes.MapGroup("/api/rooms");

        group.MapGet("/browse-folders", (string? path) =>
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                var drives = DriveInfo.GetDrives()
                    .Where(d => d.IsReady)
                    .Select(d => new FolderEntry(d.RootDirectory.FullName, d.RootDirectory.FullName))
                    .ToList();
                return Results.Ok(new FolderBrowseResponse(string.Empty, null, drives));
            }

            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(path.Trim());
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { error = $"Invalid path: {ex.Message}" });
            }

            if (!Directory.Exists(fullPath))
            {
                return Results.NotFound(new { error = $"Directory not found: '{fullPath}'." });
            }

            var parent = Directory.GetParent(fullPath)?.FullName;
            var entries = new List<FolderEntry>();
            try
            {
                foreach (var dir in Directory.EnumerateDirectories(fullPath).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
                {
                    entries.Add(new FolderEntry(Path.GetFileName(dir), dir));
                }
            }
            catch (UnauthorizedAccessException)
            {
                return Results.BadRequest(new { error = $"Access denied to '{fullPath}'." });
            }

            return Results.Ok(new FolderBrowseResponse(fullPath, parent, entries));
        });

        group.MapGet("/", async (AsterlyDbContext db, IConfiguration configuration, CancellationToken ct) =>
        {
            var rooms = await db.ChatRooms
                .AsNoTracking()
                .Include(r => r.RoomBots)
                .ThenInclude(rb => rb.BotDefinition)
                .OrderBy(r => r.CreatedAt)
                .ThenBy(r => r.Name)
                .ToListAsync(ct);

            return Results.Ok(rooms.Select(room => ToResponse(room, configuration)).ToList());
        });

        group.MapGet("/{id:guid}", async (Guid id, AsterlyDbContext db, IConfiguration configuration, CancellationToken ct) =>
        {
            var room = await LoadRoomWithBotsAsync(db, id, asNoTracking: true, ct);
            return room is null ? Results.NotFound() : Results.Ok(ToResponse(room, configuration));
        });

        group.MapPut("/{id:guid}/turbo-mode", async (
            Guid id,
            TurboModeRequest request,
            AsterlyDbContext db,
            HttpContext httpContext,
            InMemoryRunRegistry runRegistry,
            IConfiguration configuration,
            CancellationToken ct) =>
        {
            if (request.Enabled is not bool enabled)
            {
                return Results.BadRequest(new { error = "Enabled is required." });
            }

            var room = await db.ChatRooms.FirstOrDefaultAsync(r => r.Id == id, ct);
            if (room is null)
            {
                return Results.NotFound();
            }

            // Issue 584: turning Turbo Mode on is refused when the administrator forbids it, and nothing about the
            // room is written - a refusal is not a change. Turning it off is always allowed, otherwise the policy
            // would itself lock a room into the state it forbids. Issue 680 AC3: the refusal is still recorded, so an
            // operator can see who tried, under its own action; never as turbo.mode_changed, which would look like a
            // change that happened. The room is resolved first so a probe against an unknown id cannot grow the table.
            if (enabled && !TurboModePolicy.IsAllowed(configuration))
            {
                db.AuditEntries.Add(AuditLog.Create(
                    "turbo.policy_denied",
                    room.Id,
                    botName: null,
                    target: "turbo-mode",
                    outcome: "denied",
                    detail: $"Refused: {TurboModePolicy.AllowedKey} is off in configuration. The stored flag was not changed.",
                    clientIp: httpContext.Connection.RemoteIpAddress?.ToString(),
                    runId: runRegistry.ActiveRunId(room.Id)));
                await db.SaveChangesAsync(ct);

                return Results.Json(new { error = $"Turbo Mode is disabled by policy ({TurboModePolicy.AllowedKey})." },
                    statusCode: StatusCodes.Status403Forbidden);
            }

            if (room.TurboModeEnabled != enabled)
            {
                room.TurboModeEnabled = enabled;
                db.AuditEntries.Add(AuditLog.Create(
                    "turbo.mode_changed",
                    room.Id,
                    botName: null,
                    target: "turbo-mode",
                    outcome: enabled ? "enabled" : "disabled",
                    detail: "Preference updated for this room.",
                    clientIp: httpContext.Connection.RemoteIpAddress?.ToString(),
                    runId: runRegistry.ActiveRunId(room.Id)));
                await db.SaveChangesAsync(ct);
            }

            var updated = await LoadRoomWithBotsAsync(db, id, asNoTracking: true, ct);
            return Results.Ok(ToResponse(updated!, configuration));
        });

        // Issue 559: heartbeat and stall watchdog per room, without editing appsettings. The stored value only
        // overrides the configuration, so a room that was never changed keeps following appsettings.
        group.MapGet("/{id:guid}/automation", async (
            Guid id,
            HttpContext httpContext,
            AsterlyDbContext db,
            IConfiguration configuration,
            CancellationToken ct) =>
        {
            var room = await db.ChatRooms.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id, ct);
            if (room is null)
            {
                return Results.NotFound();
            }

            var (stored, version) = await RoomAutomationOverride.LoadWithVersionAsync(db, room.Id, ct);
            // The tag names the state this answer describes, so a later save can say which state it edited (issue 577).
            httpContext.Response.Headers.ETag = QuoteTag(version);
            return Results.Ok(RoomAutomationOverride.State(RoomAutomationOverride.Resolve(Configured(room.Name, configuration), stored)
                ?? RoomAutomationOverride.OffBase(room.Name)));
        });

        group.MapPut("/{id:guid}/automation", async (
            Guid id,
            RoomAutomationRequest request,
            AsterlyDbContext db,
            IConfiguration configuration,
            HttpContext httpContext,
            InMemoryRunRegistry runRegistry,
            CancellationToken ct) =>
        {
            var room = await db.ChatRooms.FirstOrDefaultAsync(r => r.Id == id, ct);
            if (room is null)
            {
                return Results.NotFound();
            }

            if (room.IsDirect)
            {
                return Results.BadRequest(new { error = "Direct chats have no room automation." });
            }

            // A job that is off reports interval 0, and the UI posts the whole effective state, so 0 arrives on every
            // save. It means "no interval chosen", not "run every 0 minutes" and not an out-of-range value: drop it
            // before validating, otherwise turning a switch on in a quiet room answers with a 400.
            var requested = RoomAutomationOverride.WithUnsetIntervals(
                new RoomAutomationOverride(
                    request.HeartbeatEnabled, request.HeartbeatMinutes, request.WatchdogEnabled, request.StallMinutes,
                    request.HeartbeatPrompt, request.WatchdogMessage));

            if ((requested.HeartbeatEnabled is not false && !IsValidOptional(requested.HeartbeatMinutes))
                || (requested.WatchdogEnabled is not false && !IsValidOptional(requested.StallMinutes)))
            {
                return Results.BadRequest(new
                {
                    error = $"Intervals must be between {RoomAutomationOverride.MinIntervalMinutes} and " +
                            $"{RoomAutomationOverride.MaxIntervalMinutes} minutes.",
                });
            }

            // Issue 581: the text is what the room is actually asked, so the markers the automation reads back out of
            // the replies are part of its contract. A blank field is not a text and is not validated: it clears the
            // stored one, which restores the configured or default text.
            var heartbeatText = request.HeartbeatPrompt;
            var watchdogText = request.WatchdogMessage;
            if (TextError(heartbeatText, "Heartbeat prompt", RoomAutomation.IdleMarker) is { } heartbeatError)
            {
                return Results.BadRequest(new { error = heartbeatError });
            }

            if (TextError(watchdogText, "Watchdog message", RoomAutomation.IdleMarker, RoomAutomation.NeedsUserMarker) is { } watchdogError)
            {
                return Results.BadRequest(new { error = watchdogError });
            }

            var configured = Configured(room.Name, configuration);
            var (stored, currentVersion) = await RoomAutomationOverride.LoadWithVersionAsync(db, id, ct);

            // The merge below starts from the row it just read, so a client that read a different state would silently
            // undo whatever happened in between (issue 577). If-Match carries the tag from that read; a client that
            // sends none has no state to be stale about, so its write stays unconditional.
            if (httpContext.Request.Headers.IfMatch is { Count: > 0 } ifMatch
                && !IfMatchAccepts(ifMatch, currentVersion))
            {
                // 409 rather than RFC 9110's 412 for a failed If-Match, matching the decision recorded on issue 577
                // and the client's single "someone else saved first" branch.
                return Results.Conflict(new
                {
                    error = "Another change to this room's automation landed first. Reload the current state and apply your edit again.",
                });
            }

            var before = RoomAutomationOverride.State(RoomAutomationOverride.Resolve(configured, stored));
            var merged = new RoomAutomationOverride(
                requested.HeartbeatEnabled ?? stored?.HeartbeatEnabled,
                requested.HeartbeatMinutes ?? stored?.HeartbeatMinutes,
                requested.WatchdogEnabled ?? stored?.WatchdogEnabled,
                requested.StallMinutes ?? stored?.StallMinutes,
                RoomAutomationOverride.MergeText(heartbeatText, stored?.HeartbeatPrompt),
                RoomAutomationOverride.MergeText(watchdogText, stored?.WatchdogMessage));

            // A change that resolves to exactly the configured state needs no row: dropping it lets the room keep
            // following appsettings, including future edits there. The comparison is on the views, not the records: a
            // configured entry that never mentioned a text and the default it falls back to are the same state to the
            // user, and comparing records would write a row for a save that changed nothing (issue 581).
            var effective = RoomAutomationOverride.Resolve(configured, merged);
            var wantsNoOverride = merged.IsEmpty
                || configured is not null
                && effective is not null
                && RoomAutomationOverride.State(effective).Equals(RoomAutomationOverride.State(configured));
            var saved = wantsNoOverride ? EmptyOverride : merged;
            await RoomAutomationOverride.SaveAsync(db, id, saved, ct);

            var result = RoomAutomationOverride.State(await EffectiveConfigAsync(db, room, configuration, ct));
            // The tag of the state just written, so the caller's next save has a precondition that holds.
            httpContext.Response.Headers.ETag = QuoteTag(RoomAutomationOverride.VersionFor(saved));
            // "disabled"/"enabled" would misreport the common case: turning one job off in a room that keeps the
            // other running. The audit says whether automation started, stopped or just changed.
            var anyAfter = result.HeartbeatEnabled || result.WatchdogEnabled;
            var anyBefore = before.HeartbeatEnabled || before.WatchdogEnabled;
            // Issue 581: the text is part of what changed, and an audit reader needs to see that the prompt the bots
            // act on was rewritten, not just that a switch moved.
            var changed = new List<string>();
            if (result.HeartbeatPrompt != before.HeartbeatPrompt)
            {
                changed.Add("heartbeat text");
            }

            if (result.WatchdogMessage != before.WatchdogMessage)
            {
                changed.Add("watchdog text");
            }

            db.AuditEntries.Add(AuditLog.Create(
                "room.automation_changed",
                room.Id,
                botName: null,
                target: "automation",
                outcome: !anyAfter ? "disabled" : anyBefore ? "updated" : "enabled",
                detail: $"Heartbeat {(result.HeartbeatEnabled ? $"on every {result.HeartbeatMinutes} min" : "off")}; " +
                        $"watchdog {(result.WatchdogEnabled ? $"on after {result.StallMinutes} min idle" : "off")}" +
                        (changed.Count > 0 ? $"; changed {string.Join(" and ", changed)}." : "."),
                clientIp: httpContext.Connection.RemoteIpAddress?.ToString(),
                runId: runRegistry.ActiveRunId(room.Id)));
            await db.SaveChangesAsync(ct);
            return Results.Ok(result);
        });

        group.MapPut("/{id:guid}/archive", async (
            Guid id,
            ArchiveRoomRequest request,
            AsterlyDbContext db,
            IConfiguration configuration,
            CancellationToken ct) =>
        {
            if (request.IsArchived is not bool isArchived)
            {
                return Results.BadRequest(new { error = "IsArchived is required." });
            }

            var room = await LoadRoomWithBotsAsync(db, id, asNoTracking: false, ct);
            if (room is null)
            {
                return Results.NotFound();
            }

            if (room.IsDirect)
            {
                return Results.BadRequest(new { error = "Direct chats cannot be archived." });
            }

            room.IsArchived = isArchived;
            await db.SaveChangesAsync(ct);
            return Results.Ok(ToResponse(room, configuration));
        });

        group.MapPost("/", async (RoomUpsertRequest request, AsterlyDbContext db, IConfiguration configuration, HttpContext httpContext, CancellationToken ct) =>
        {
            var validationError = ValidateRoomRequest(request, RunLimits.Read(configuration));
            if (validationError is not null)
            {
                return validationError;
            }

            var normalizedName = request.Name.Trim();
            if (await HasDuplicateRoomNameAsync(db, normalizedName, excludedRoomId: null, ct))
            {
                return Results.Conflict(new { error = $"A room named '{normalizedName}' already exists." });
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

            if (!JsonBindingHelpers.TryNormalizeStringArrayJson(request.PluginBindingsJson, "PluginBindingsJson", out var normalizedPluginsJson, out var pluginError))
            {
                return Results.BadRequest(new { error = pluginError });
            }

            if (!JsonBindingHelpers.TryNormalizeStringArrayJson(request.AllowedFoldersJson, "AllowedFoldersJson", out var normalizedFoldersJson, out var folderError))
            {
                return Results.BadRequest(new { error = folderError });
            }

            var room = new ChatRoom
            {
                Id = Guid.NewGuid(),
                Name = normalizedName,
                MaxConsecutiveTurns = request.MaxConsecutiveTurns ?? 50,
                MentionOnly = request.MentionOnly ?? false,
                MaxTokensPerRun = request.MaxTokensPerRun is >= 0 ? request.MaxTokensPerRun : null,
                Rules = request.Rules?.Trim() ?? string.Empty,
                ProjectContext = request.ProjectContext?.Trim() ?? string.Empty,
                ModelIdOverride = NormalizeModelId(request.ModelIdOverride),
                PluginBindingsJson = normalizedPluginsJson,
                AllowedFoldersJson = normalizedFoldersJson
            };

            for (var i = 0; i < distinctBotIds.Count; i++)
            {
                room.RoomBots.Add(new RoomBot
                {
                    ChatRoomId = room.Id,
                    BotDefinitionId = distinctBotIds[i],
                    DisplayOrder = i,
                    ModelIdOverride = NormalizeModelId(request.BotModelIdOverrides?.GetValueOrDefault(distinctBotIds[i]))
                });
            }

            db.ChatRooms.Add(room);
            AuditRulesChange(db, room.Id, string.Empty, room.Rules, httpContext);
            AuditProjectContextChange(db, room.Id, string.Empty, room.ProjectContext, httpContext);
            AuditScopeChange(db, room.Id, "room.folders.changed", "allowed-folders", null, room.AllowedFoldersJson, httpContext);
            AuditScopeChange(db, room.Id, "room.plugins.changed", "plugin-bindings", null, room.PluginBindingsJson, httpContext);
            await db.SaveChangesAsync(ct);

            var created = await LoadRoomWithBotsAsync(db, room.Id, asNoTracking: true, ct);
            return Results.Created($"/api/rooms/{room.Id}", ToResponse(created!, configuration));
        });

        group.MapPost("/direct/{botId:guid}", async (Guid botId, AsterlyDbContext db, IConfiguration configuration, CancellationToken ct) =>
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
                return Results.Ok(ToResponse(existing, configuration));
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
            return Results.Created($"/api/rooms/{room.Id}", ToResponse(created!, configuration));
        });

        group.MapPut("/{id:guid}", async (Guid id, RoomUpsertRequest request, AsterlyDbContext db, IConfiguration configuration, HttpContext httpContext, CancellationToken ct) =>
        {
            var room = await LoadRoomWithBotsAsync(db, id, asNoTracking: false, ct);
            if (room is null)
            {
                return Results.NotFound();
            }

            if (room.IsDirect)
            {
                return Results.BadRequest(new { error = "Direct chats cannot be edited." });
            }

            var validationError = ValidateRoomRequest(request, RunLimits.Read(configuration));
            if (validationError is not null)
            {
                return validationError;
            }

            var normalizedName = request.Name.Trim();
            if (await HasDuplicateRoomNameAsync(db, normalizedName, excludedRoomId: id, ct))
            {
                return Results.Conflict(new { error = $"A room named '{normalizedName}' already exists." });
            }

            room.Name = normalizedName;
            if (request.MaxConsecutiveTurns.HasValue)
            {
                room.MaxConsecutiveTurns = request.MaxConsecutiveTurns.Value;
            }
            if (request.MentionOnly.HasValue)
            {
                room.MentionOnly = request.MentionOnly.Value;
            }
            if (request.MaxTokensPerRun.HasValue)
            {
                // -1 resets the room to inherit the endpoint or global budget; 0 is unlimited.
                room.MaxTokensPerRun = request.MaxTokensPerRun >= 0 ? request.MaxTokensPerRun : null;
            }
            if (request.Rules is not null)
            {
                // Omitted keeps the rules; an empty string clears them.
                var newRules = request.Rules.Trim();
                AuditRulesChange(db, room.Id, room.Rules, newRules, httpContext);
                room.Rules = newRules;
            }
            if (request.ProjectContext is not null)
            {
                var newProjectContext = request.ProjectContext.Trim();
                AuditProjectContextChange(db, room.Id, room.ProjectContext, newProjectContext, httpContext);
                room.ProjectContext = newProjectContext;
            }
            if (request.ModelIdOverride is not null)
            {
                // Omitted keeps the override; an empty string clears it.
                room.ModelIdOverride = NormalizeModelId(request.ModelIdOverride);
            }
            if (request.PluginBindingsJson is not null)
            {
                if (!JsonBindingHelpers.TryNormalizeStringArrayJson(request.PluginBindingsJson, "PluginBindingsJson", out var normalizedPluginsJson, out var pluginError))
                {
                    return Results.BadRequest(new { error = pluginError });
                }
                AuditScopeChange(db, room.Id, "room.plugins.changed", "plugin-bindings", room.PluginBindingsJson, normalizedPluginsJson, httpContext);
                room.PluginBindingsJson = normalizedPluginsJson;
            }
            if (request.AllowedFoldersJson is not null)
            {
                if (!JsonBindingHelpers.TryNormalizeStringArrayJson(request.AllowedFoldersJson, "AllowedFoldersJson", out var normalizedFoldersJson, out var folderError))
                {
                    return Results.BadRequest(new { error = folderError });
                }
                AuditScopeChange(db, room.Id, "room.folders.changed", "allowed-folders", room.AllowedFoldersJson, normalizedFoldersJson, httpContext);
                room.AllowedFoldersJson = normalizedFoldersJson;
            }

            await db.SaveChangesAsync(ct);
            return Results.Ok(ToResponse(room, configuration));
        });

        group.MapGet("/{id:guid}/index", async (
            Guid id,
            AsterlyDbContext db,
            RoomCodeIndexService indexService,
            CancellationToken ct) =>
        {
            var exists = await db.ChatRooms.AsNoTracking().AnyAsync(r => r.Id == id, ct);
            if (!exists)
            {
                return Results.NotFound(new { error = "Room not found." });
            }

            return Results.Ok(indexService.GetStatus(id));
        });

        group.MapPost("/{id:guid}/index", async (
            Guid id,
            AsterlyDbContext db,
            RoomCodeIndexService indexService,
            CancellationToken ct) =>
        {
            var room = await db.ChatRooms.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id, ct);
            if (room is null)
            {
                return Results.NotFound(new { error = "Room not found." });
            }

            IReadOnlyList<string> folders = string.IsNullOrWhiteSpace(room.AllowedFoldersJson)
                ? []
                : JsonSerializer.Deserialize<List<string>>(room.AllowedFoldersJson) ?? [];

            var status = indexService.RefreshIndex(id, folders);
            return Results.Ok(status);
        });

        group.MapPut("/{id:guid}/plugins", async (
            Guid id,
            UpdateRoomPluginsRequest request,
            AsterlyDbContext db,
            HttpContext httpContext,
            IConfiguration configuration,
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

            var newBindings = JsonSerializer.Serialize(distinctPlugins);
            AuditScopeChange(db, room.Id, "room.plugins.changed", "plugin-bindings", room.PluginBindingsJson, newBindings, httpContext);
            room.PluginBindingsJson = newBindings;
            await db.SaveChangesAsync(ct);

            return Results.Ok(ToResponse(room, configuration));
        });

        group.MapDelete("/{id:guid}", async (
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

            // Read before deleting: a malformed opt-in list must not leave a half-erased room.
            var backupCopyNames = await ReadBackupCopyNamesAsync(httpContext, ct);
            if (backupCopyNames is null)
            {
                return Results.BadRequest(new { error = "The backup copy list is not a valid JSON array of file names." });
            }

            var cancelledRunId = await CancelActiveRunAndWaitAsync(runRegistry, id, ct);
            db.AuditEntries.Add(AuditLog.Create(
                "room.deleted",
                id,
                botName: null,
                target: room.Name,
                outcome: cancelledRunId is null ? "deleted" : "cancelled_active_run",
                detail: cancelledRunId is null ? "Room deleted." : "Room deleted; its active run was cancelled first.",
                clientIp: httpContext.Connection.RemoteIpAddress?.ToString(),
                runId: cancelledRunId));
            db.ChatRooms.Remove(room);
            await db.SaveChangesAsync(ct);
            await EraseAfterDeleteAsync(db, id, room.Name, backupCopyNames, httpContext, ct);
            return Results.NoContent();
        });

        group.MapPut("/{id:guid}/bots", async (
            Guid id,
            UpdateRoomBotsRequest request,
            AsterlyDbContext db,
            IConfiguration configuration,
            CancellationToken ct) =>
        {
            var room = await db.ChatRooms
                .Include(r => r.RoomBots)
                .FirstOrDefaultAsync(r => r.Id == id, ct);

            if (room is null)
            {
                return Results.NotFound();
            }

            if (room.IsDirect)
            {
                return Results.BadRequest(new { error = "Direct chats cannot be edited." });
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
                    if (request.BotModelIdOverrides is not null)
                    {
                        // A supplied map replaces every override; a bot missing from it is cleared.
                        existing.ModelIdOverride = NormalizeModelId(request.BotModelIdOverrides.GetValueOrDefault(botId));
                    }
                }
                else
                {
                    db.RoomBots.Add(new RoomBot
                    {
                        ChatRoomId = room.Id,
                        BotDefinitionId = botId,
                        DisplayOrder = i,
                        ModelIdOverride = NormalizeModelId(request.BotModelIdOverrides?.GetValueOrDefault(botId))
                    });
                }
            }

            await db.SaveChangesAsync(ct);

            var updated = await LoadRoomWithBotsAsync(db, id, asNoTracking: true, ct);
            return Results.Ok(ToResponse(updated!, configuration));
        });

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

            var backupCopyNames = await ReadBackupCopyNamesAsync(httpContext, ct);
            if (backupCopyNames is null)
            {
                return Results.BadRequest(new { error = "The backup copy list is not a valid JSON array of file names." });
            }

            // Cancel first and wait: the run's own cleanup would otherwise race the deletion below.
            var cancelledRunId = await CancelActiveRunAndWaitAsync(runRegistry, id, ct);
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
            await EraseAfterDeleteAsync(db, id, room.Name, backupCopyNames, httpContext, ct);
            return Results.NoContent();
        });

        // What the delete confirmation must tell the user about existing backups (#598): how many copies still hold
        // the content, when the newest was written, and their file names - names only, never content, and never a
        // path outside the database's own backup folder. The names are the snapshot the opt-in sends back, so a copy
        // written after this response is never removed as a side effect of clearing a room.
        group.MapGet("/backups", (AsterlyDbContext db) =>
        {
            var copies = DatabaseMaintenance.ListBackupCopies(db.Database.GetDbConnection());
            return Results.Ok(new
            {
                count = copies.Names.Count,
                newestUtc = copies.NewestUtc?.ToUnixTimeSeconds(),
                names = copies.Names,
            });
        });

        group.MapGet("/{id:guid}/approvals", async (
            Guid id,
            string? status,
            AsterlyDbContext db,
            CancellationToken ct) =>
        {
            var roomExists = await db.ChatRooms.AnyAsync(r => r.Id == id, ct);
            if (!roomExists)
            {
                return Results.NotFound();
            }

            return Results.Ok(await ListApprovalsAsync(db.PendingApprovals.Where(a => a.ChatRoomId == id), status, ct));
        });

        // Cross-room view, e.g. every approval still waiting for a human decision.
        routes.MapGet("/api/approvals", async (string? status, AsterlyDbContext db, CancellationToken ct) =>
            Results.Ok(await ListApprovalsAsync(db.PendingApprovals, status, ct)));

        return routes;
    }

    /// <summary>
    /// Reads the backup copies the user agreed to remove from a delete request (#598). Returns null only when a body
    /// was sent but could not be read as the expected list, so a malformed opt-in is a 400 before anything is erased;
    /// a request with no body means "keep every backup", which is the default the owner approved.
    /// </summary>
    private static async Task<IReadOnlyList<string>?> ReadBackupCopyNamesAsync(HttpContext httpContext, CancellationToken ct)
    {
        if (!httpContext.Request.HasJsonContentType())
        {
            return [];
        }

        try
        {
            var request = await JsonSerializer.DeserializeAsync<EraseBackupCopiesRequest>(
                httpContext.Request.Body,
                new JsonSerializerOptions(JsonSerializerDefaults.Web),
                ct);
            return request?.BackupCopyNames ?? [];
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Finishes an erasure (#598) after the rows are committed: the WAL is checkpointed so nothing deleted stays
    /// readable in <c>-wal</c>, and, only when the user opted in on the confirmation, the listed backup copies are
    /// removed, because a backup is the one place the content survives. Failures are audited rather than thrown so a
    /// completed delete is not turned into a failed request.
    /// </summary>
    private static async Task EraseAfterDeleteAsync(
        AsterlyDbContext db,
        Guid roomId,
        string roomName,
        IReadOnlyList<string> backupCopyNames,
        HttpContext httpContext,
        CancellationToken ct)
    {
        var conn = db.Database.GetDbConnection();
        // Retires the -wal file, which is where the deleted bytes still live until this runs (#598).
        await DatabaseMaintenance.CheckpointAfterErasureAsync(conn, ct);

        if (backupCopyNames.Count > 0)
        {
            var removed = DatabaseMaintenance.DeleteBackupCopies(conn, backupCopyNames);
            db.AuditEntries.Add(AuditLog.Create(
                "room.backups.deleted",
                roomId,
                botName: null,
                target: roomName,
                outcome: removed > 0 ? "succeeded" : "none_found",
                detail: $"{removed} of {backupCopyNames.Count} backup copies listed at confirmation were deleted.",
                clientIp: httpContext.Connection.RemoteIpAddress?.ToString()));
            await db.SaveChangesAsync(ct);
        }
    }

    private static Task<List<PendingApprovalResponse>> ListApprovalsAsync(
        IQueryable<PendingApproval> query,
        string? status,
        CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(status))
        {
            var normalizedStatus = status.Trim();
            query = query.Where(a => a.Status == normalizedStatus);
        }

        return query
            .AsNoTracking()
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
    }

    public const int MaxRoomRulesLength = 4000;
    public const int MaxRoomProjectContextLength = 4000;

    internal static string? NormalizeModelId(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>
    /// Audits a rules change: first 200 characters, redacted, or "(cleared)". No entry when unchanged. When a run is
    /// active in the room, the entry carries its RunId (the change applies from the next run).
    /// </summary>
    internal static void AuditRulesChange(AsterlyDbContext db, Guid roomId, string oldRules, string newRules, HttpContext httpContext)
        => AuditRoomInstructionsChange(db, roomId, "rules", oldRules, newRules, httpContext);

    internal static void AuditProjectContextChange(
        AsterlyDbContext db,
        Guid roomId,
        string oldContext,
        string newContext,
        HttpContext httpContext)
        => AuditRoomInstructionsChange(db, roomId, "project-context", oldContext, newContext, httpContext);

    /// <summary>
    /// Records a change to what a room's tools can reach: its allowed folders or its plugin bindings (#286). Both
    /// values are JSON arrays; blank counts as "[]", and an unchanged value writes nothing.
    /// </summary>
    internal static void AuditScopeChange(
        AsterlyDbContext db,
        Guid roomId,
        string action,
        string target,
        string? oldJson,
        string? newJson,
        HttpContext httpContext)
    {
        var oldValue = string.IsNullOrWhiteSpace(oldJson) ? "[]" : oldJson.Trim();
        var newValue = string.IsNullOrWhiteSpace(newJson) ? "[]" : newJson.Trim();
        if (oldValue == newValue)
        {
            return;
        }

        db.AuditEntries.Add(AuditLog.Create(
            action,
            roomId,
            botName: null,
            target,
            outcome: "updated",
            detail: SecretRedactor.Redact($"{oldValue} -> {newValue}"),
            clientIp: httpContext.Connection.RemoteIpAddress?.ToString(),
            runId: httpContext.RequestServices.GetService<InMemoryRunRegistry>()?.ActiveRunId(roomId)));
    }

    private static void AuditRoomInstructionsChange(
        AsterlyDbContext db,
        Guid roomId,
        string target,
        string oldValue,
        string newValue,
        HttpContext httpContext)
    {
        if (oldValue == newValue)
        {
            return;
        }

        var detail = newValue.Length > 0
            ? SecretRedactor.Redact(newValue[..Math.Min(newValue.Length, 200)])
            : "(cleared)";
        db.AuditEntries.Add(AuditLog.Create(
            "room.instructions_changed",
            roomId,
            botName: null,
            target,
            outcome: "updated",
            detail: detail,
            clientIp: httpContext.Connection.RemoteIpAddress?.ToString(),
            runId: httpContext.RequestServices.GetService<InMemoryRunRegistry>()?.ActiveRunId(roomId)));
    }

    /// <summary>
    /// Cancels the room's active run, if any, and waits briefly for it to finish so its cleanup cannot race a
    /// deletion. Returns the id of the run that was cancelled, or null when none was active.
    /// </summary>
    internal static async Task<Guid?> CancelActiveRunAndWaitAsync(InMemoryRunRegistry runRegistry, Guid roomId, CancellationToken ct)
    {
        var runId = runRegistry.ActiveRunId(roomId);
        if (runId is null)
        {
            return null;
        }

        runRegistry.CancelRun(roomId);
        for (var i = 0; i < 50 && runRegistry.IsRunActive(roomId); i++)
        {
            await Task.Delay(100, ct);
        }

        return runId;
    }

    internal const int MaxRoomNameLength = 100;

    private static async Task<bool> HasDuplicateRoomNameAsync(
        AsterlyDbContext db,
        string normalizedName,
        Guid? excludedRoomId,
        CancellationToken ct)
    {
        var query = db.ChatRooms.Where(room => !room.IsDirect);
        if (excludedRoomId.HasValue)
        {
            query = query.Where(room => room.Id != excludedRoomId.Value);
        }

        var existingNames = await query.Select(room => room.Name).ToListAsync(ct);
        return existingNames.Any(name => string.Equals(name, normalizedName, StringComparison.OrdinalIgnoreCase));
    }

    private static IResult? ValidateRoomRequest(RoomUpsertRequest request, RunLimits limits)
    {
        if (string.IsNullOrWhiteSpace(request.Name))
        {
            return Results.BadRequest(new { error = "Room name is required." });
        }

        if (request.Name.Trim().Length > MaxRoomNameLength)
        {
            return Results.BadRequest(new { error = $"Room name cannot exceed {MaxRoomNameLength} characters." });
        }

        if (request.MaxConsecutiveTurns is < 0 or > 100)
        {
            return Results.BadRequest(new { error = "MaxConsecutiveTurns must be 0 (use the global limit) or between 1 and 100." });
        }

        if (request.MaxConsecutiveTurns > limits.MaxTurnsPerRun)
        {
            return Results.BadRequest(new
            {
                error = $"MaxConsecutiveTurns cannot exceed the global limit of {limits.MaxTurnsPerRun} turns per run (Limits:MaxTurnsPerRun)."
            });
        }

        if (request.Rules?.Trim().Length > MaxRoomRulesLength)
        {
            return Results.BadRequest(new { error = $"Room rules cannot exceed {MaxRoomRulesLength} characters." });
        }

        if (request.ProjectContext?.Trim().Length > MaxRoomProjectContextLength)
        {
            return Results.BadRequest(new { error = $"Room project context cannot exceed {MaxRoomProjectContextLength} characters." });
        }

        if (request.MaxTokensPerRun is < -1)
        {
            return Results.BadRequest(new { error = "MaxTokensPerRun must be -1 (inherit), 0 (unlimited) or a positive number." });
        }

        return null;
    }

    private static bool IsValidInterval(int minutes) =>
        minutes is >= RoomAutomationOverride.MinIntervalMinutes and <= RoomAutomationOverride.MaxIntervalMinutes;

    /// <summary>An interval that was left unset (null, or 0 normalised away by WithUnsetIntervals) is always valid.</summary>
    private static bool IsValidOptional(int? minutes) => minutes is null || IsValidInterval(minutes.Value);

    /// <summary>
    /// Why an automation text cannot be saved, or null when it can. A text left out of the request or blank is not
    /// validated, because it stores nothing and the room falls back to the configured or default text (issue 581).
    /// The markers are required because the idle detection reads them back out of the replies: a text without them
    /// makes a room that never stops being nudged, and nothing in the UI would explain why.
    /// </summary>
    private static string? TextError(string? text, string label, params string[] requiredMarkers)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        if (text.Trim().Length > RoomAutomationOverride.MaxTextLength)
        {
            return $"{label} cannot exceed {RoomAutomationOverride.MaxTextLength} characters.";
        }

        var missing = requiredMarkers.Where(m => !text.Contains(m, StringComparison.OrdinalIgnoreCase)).ToList();
        return missing.Count > 0
            ? $"{label} must contain {string.Join(" and ", missing.Select(m => $"'{m}'"))}, because the automation reads it back from the replies."
            : null;
    }

    private static RoomAutomationOverride EmptyOverride { get; } = new(null, null, null, null);

    /// <summary>An ETag header value: the strong form, quoted, of the tag the body and If-Match both use.</summary>
    private static string QuoteTag(string tag) => $"\"{tag}\"";

    /// <summary>
    /// Whether an If-Match header accepts the current state. A wildcard and a malformed header accept everything: the
    /// precondition protects against a lost write, and refusing a save because a client sent a tag we cannot parse
    /// would break a caller that never touches automation at all.
    /// </summary>
    private static bool IfMatchAccepts(StringValues ifMatch, string currentTag)
    {
        var quoted = QuoteTag(currentTag);
        foreach (var candidate in ifMatch.SelectMany(v => (v ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)))
        {
            // A weak tag ([W/"x"]) from a proxy still names the state it came from, so compare the value inside it.
            var value = candidate.StartsWith("W/", StringComparison.OrdinalIgnoreCase) ? candidate[2..] : candidate;
            if (value == "*" || value == quoted || value.Trim('"') == currentTag)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The appsettings entry for this room's name, or null when the file never listed it.</summary>
    private static RoomAutomationRoom? Configured(string roomName, IConfiguration configuration) =>
        // A renamed room follows the new entry, matching how TickRoomAsync looks rooms up by name.
        RoomAutomationOptions.Read(configuration).Rooms
            .FirstOrDefault(r => string.Equals(r.Name, roomName, StringComparison.OrdinalIgnoreCase));

    /// <summary>What the automation really does for this room right now: appsettings with the stored override on top.</summary>
    private static async Task<RoomAutomationRoom> EffectiveConfigAsync(AsterlyDbContext db, ChatRoom room, IConfiguration configuration, CancellationToken ct)
    {
        return RoomAutomationOverride.Resolve(Configured(room.Name, configuration), await RoomAutomationOverride.LoadAsync(db, room.Id, ct))
            ?? RoomAutomationOverride.OffBase(room.Name);
    }

    private static Task<ChatRoom?> LoadRoomWithBotsAsync(
        AsterlyDbContext db,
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

    private static RoomResponse ToResponse(ChatRoom room, IConfiguration configuration) => new(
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
                rb.DisplayOrder,
                rb.ModelIdOverride))
            .ToList(),
        room.MemorySummary,
        room.MemoryUpdatedAt,
        room.MentionOnly,
        room.MaxTokensPerRun,
        room.Rules,
        // The effective state, not the stored one: a room whose flag predates the policy must not render as Turbo-on.
        TurboModePolicy.Effective(room.TurboModeEnabled, configuration),
        room.IsArchived,
        room.ProjectContext,
        room.AllowedFoldersJson,
        room.ModelIdOverride);

    public sealed record RoomUpsertRequest(
        string Name,
        int? MaxConsecutiveTurns,
        IReadOnlyList<Guid>? BotIds,
        string? PluginBindingsJson = null,
        bool? MentionOnly = null,
        int? MaxTokensPerRun = null,
        string? Rules = null,
        string? ProjectContext = null,
        string? AllowedFoldersJson = null,
        string? ModelIdOverride = null,
        IReadOnlyDictionary<Guid, string?>? BotModelIdOverrides = null);

    /// <param name="BotModelIdOverrides">Per-bot model overrides; null keeps the stored ones.</param>
    public sealed record UpdateRoomBotsRequest(
        IReadOnlyList<Guid> BotIds,
        IReadOnlyDictionary<Guid, string?>? BotModelIdOverrides = null);

    public sealed record UpdateRoomPluginsRequest(IReadOnlyList<string> PluginIds);

    public sealed record TurboModeRequest(bool? Enabled);

    /// <summary>
    /// The backup copies the user agreed to remove on the delete confirmation (#598). The names are exactly those the
    /// confirmation listed (<c>GET /api/rooms/backups</c>); a copy written afterwards is never in the list, and each
    /// name is resolved inside the database's own backup folder before anything is removed.
    /// </summary>
    public sealed record EraseBackupCopiesRequest(IReadOnlyList<string> BackupCopyNames);

    public sealed record ArchiveRoomRequest(bool? IsArchived);

    public sealed record RoomBotSummary(
        Guid Id,
        string Name,
        string RoleDescription,
        string AvatarIcon,
        string AvatarColor,
        bool IsEnabled,
        int DisplayOrder,
        string? ModelIdOverride = null);

    public sealed record RoomResponse(
        Guid Id,
        string Name,
        int MaxConsecutiveTurns,
        string PluginBindingsJson,
        bool IsDirect,
        Guid? DirectBotId,
        DateTimeOffset CreatedAt,
        IReadOnlyList<RoomBotSummary> Bots,
        string MemorySummary,
        DateTimeOffset? MemoryUpdatedAt,
        bool MentionOnly = false,
        int? MaxTokensPerRun = null,
        string Rules = "",
        bool TurboModeEnabled = false,
        bool IsArchived = false,
        string ProjectContext = "",
        string AllowedFoldersJson = "[]",
        string? ModelIdOverride = null);

    public sealed record FolderEntry(string Name, string FullPath);

    public sealed record FolderBrowseResponse(
        string CurrentPath,
        string? ParentPath,
        IReadOnlyList<FolderEntry> Folders);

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
