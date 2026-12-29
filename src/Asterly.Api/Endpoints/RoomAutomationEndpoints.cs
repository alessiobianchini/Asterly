using Asterly.Api.Data;
using Asterly.Api.Orchestration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Primitives;

namespace Asterly.Api.Endpoints;

/// <summary>
/// The per-room automation overrides endpoint: what appsettings configures, with one stored row per room on top
/// (issues 559, 577, 581). Split out of <see cref="RoomsEndpoints"/> as part of issue 988; behaviour unchanged.
/// </summary>
internal static class RoomAutomationEndpoints
{
    public static void MapRoomAutomationEndpoints(this IEndpointRouteBuilder group)
    {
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

            var stored = await RoomAutomationOverride.LoadAsync(db, room.Id, ct);
            // The tag names the state this answer describes, so a later save can say which state it edited (issues 577,
            // 1015): the effective view — appsettings with the row on top — not the row alone.
            var state = RoomAutomationOverride.State(RoomAutomationOverride.Resolve(Configured(room.Name, configuration), stored)
                ?? RoomAutomationOverride.OffBase(room.Name));
            httpContext.Response.Headers.ETag = QuoteTag(RoomAutomationOverride.VersionFor(state));
            return Results.Ok(state);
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
            // The row read here is also the row the save below is conditioned on: reading the value and not just the
            // decoded override is what lets the write detect that another save landed in between (issue 1017).
            var (stored, storedValue) = await RoomAutomationOverride.LoadVersionedAsync(db, id, ct);
            // The state a client that read before this request would have seen, and therefore the state its If-Match
            // names (issues 577, 1015).
            var currentTag = RoomAutomationOverride.VersionFor(RoomAutomationOverride.State(
                RoomAutomationOverride.Resolve(configured, stored) ?? RoomAutomationOverride.OffBase(room.Name)));

            // The merge below starts from the row it just read, so a client that read a different state would silently
            // undo whatever happened in between (issue 577). If-Match carries the tag from that read; a client that
            // sends none has no state to be stale about, so its write stays unconditional.
            var guardsTheWrite = false;
            if (httpContext.Request.Headers.IfMatch is { Count: > 0 } ifMatch)
            {
                if (!IfMatchAccepts(ifMatch, currentTag))
                {
                    // 409 rather than RFC 9110's 412 for a failed If-Match, matching the decision recorded on issue 577
                    // and the client's single "someone else saved first" branch.
                    return AutomationConflict();
                }

                // The tag above is recomputed from this request's own read, so two requests that read the same state
                // both accept it: the precondition alone cannot see a write that landed after the read. A caller that
                // did name a state gets its write conditioned on the row it read from instead (issue 1017); a
                // wildcard asks for no such protection.
                guardsTheWrite = !IfMatchIsUnconditional(ifMatch);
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
            if (guardsTheWrite)
            {
                if (!await RoomAutomationOverride.TrySaveAsync(db, id, saved, storedValue, ct))
                {
                    // Someone else's save landed between this request's read and its write, and their change is in the
                    // row. Refusing keeps the audit honest: nothing was changed and nothing is logged (#577).
                    return AutomationConflict();
                }
            }
            else
            {
                await RoomAutomationOverride.SaveAsync(db, id, saved, ct);
            }

            var result = RoomAutomationOverride.State(await EffectiveConfigAsync(db, room, configuration, ct));
            // The tag of the state this save produced, so the caller's next save has a precondition that holds and a
            // fresh GET computes the same one (issues 577, 1015).
            httpContext.Response.Headers.ETag = QuoteTag(RoomAutomationOverride.VersionFor(result));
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

    /// <summary>The one refusal this endpoint answers with for a precondition that no longer holds.</summary>
    private static IResult AutomationConflict() => Results.Conflict(new
    {
        error = "Another change to this room's automation landed first. Reload the current state and apply your edit again.",
    });

    /// <summary>
    /// Whether an If-Match header asks for no protection at all: a lone wildcard. Such a caller cannot be refused for
    /// a state it never named, so its write stays unconditional even though the tag check passes. A header that names
    /// nothing at all (<c>If-Match: ""</c>) is not "no protection": it names no state either, so it is treated as
    /// guarded. That case is already refused by <see cref="IfMatchAccepts"/> before this is consulted, and keeping the
    /// two helpers honest about it is what stops the ordering of those checks from silently becoming an
    /// unconditional write of a privileged setting (issue 1017 review).
    /// </summary>
    private static bool IfMatchIsUnconditional(StringValues ifMatch)
    {
        var candidates = IfMatchCandidates(ifMatch).ToList();
        return candidates.Count > 0 && candidates.All(candidate => candidate == "*");
    }

    /// <summary>
    /// The tags an If-Match header offers: each value split on commas, whitespace and weak markers removed, so both
    /// helpers above and below read the header the same way.
    /// </summary>
    private static IEnumerable<string> IfMatchCandidates(StringValues ifMatch) =>
        ifMatch.SelectMany(v => (v ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Select(candidate => candidate.StartsWith("W/", StringComparison.OrdinalIgnoreCase) ? candidate[2..] : candidate);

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
        foreach (var value in IfMatchCandidates(ifMatch))
        {
            // A weak tag ([W/"x"]) from a proxy still names the state it came from, so compare the value inside it.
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
}
