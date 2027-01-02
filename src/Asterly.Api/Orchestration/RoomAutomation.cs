using System.Collections.Concurrent;
using Asterly.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Asterly.Api.Orchestration;

/// <summary>One room under automation ("Automation:Rooms:N:*").</summary>
/// <param name="Name">Room name, matched case-insensitively.</param>
/// <param name="HeartbeatMinutes">Post <see cref="HeartbeatPrompt"/> this often while the room is idle; 0 disables it.</param>
/// <param name="StallMinutes">Nudge a room that has been idle this long with unfinished work; 0 disables the watchdog.</param>
/// <param name="MaxNudgesPerWindow">Nudges allowed within <see cref="WindowHours"/> before the room is flagged for the human.</param>
/// <param name="WatchdogMessage">Text the stall watchdog posts; null means "use the default" (issue 581).</param>
public sealed record RoomAutomationRoom(
    string Name,
    int HeartbeatMinutes,
    string HeartbeatPrompt,
    int StallMinutes,
    int MaxNudgesPerWindow,
    int WindowHours,
    string? WatchdogMessage = null);

/// <summary>Settings for room automation ("Automation:*"): scheduled prompts and the idle-room stall watchdog.</summary>
public sealed record RoomAutomationOptions(bool Enabled, TimeSpan TickInterval, IReadOnlyList<RoomAutomationRoom> Rooms)
{
    public const string DefaultHeartbeatPrompt =
        "Check the repository for news: pull requests that are open, red or waiting for a fix, new or updated issues, " +
        "and merged work that needs a follow-up. Handle what you can per the room rules; if there is nothing to do, " +
        "reply starting with 'IDLE: ' and one line saying why.";

    /// <summary>The nudge a room with no text of its own gets, and what "restore the default" writes back (issue 581).</summary>
    public const string DefaultWatchdogMessage =
        "The room has been idle for " + RoomAutomation.IdleMinutesPlaceholder + " minutes with work unfinished. " +
        "The owner of the last step continues it, or the next teammate takes over; do not wait for the human. " +
        $"If everything is done, reply starting with '{RoomAutomation.IdleMarker}' and one line saying why. " +
        "If only the human can unblock you (credentials, a decision, an approval), reply starting with " +
        $"'{RoomAutomation.NeedsUserMarker}' and what you need.";

    public static RoomAutomationOptions Read(IConfiguration? configuration)
    {
        var section = configuration?.GetSection("Automation");
        var tick = section?.GetValue<int?>("TickSeconds") is int s and > 0 ? s : 60;
        var rooms = new List<RoomAutomationRoom>();
        foreach (var child in section?.GetSection("Rooms").GetChildren() ?? [])
        {
            var name = child["Name"]?.Trim();
            if (string.IsNullOrEmpty(name))
            {
                continue;
            }

            var prompt = child["HeartbeatPrompt"];
            var watchdog = child["WatchdogMessage"];
            rooms.Add(new RoomAutomationRoom(
                name,
                child.GetValue<int?>("HeartbeatMinutes") is int h and > 0 ? h : 0,
                string.IsNullOrWhiteSpace(prompt) ? DefaultHeartbeatPrompt : prompt.Trim(),
                child.GetValue<int?>("StallMinutes") is int st and >= 0 ? st : 10,
                child.GetValue<int?>("MaxNudgesPerWindow") is int n and > 0 ? n : 6,
                child.GetValue<int?>("WindowHours") is int w and > 0 ? w : 6,
                string.IsNullOrWhiteSpace(watchdog) ? null : watchdog.Trim()));
        }

        // The master switch is read on its own, not from the room count: a default install lists no room here, and a
        // loop that never starts could never see the per-room switches of issue 559. An empty room list simply means
        // the loop ticks and finds nothing, which is what lets an override turn a job on without a restart.
        return new RoomAutomationOptions(
            section?.GetValue<bool?>("Enabled") ?? true,
            TimeSpan.FromSeconds(tick),
            rooms);
    }
}

public enum AutomationAction
{
    None,

    /// <summary>Post the scheduled repository-check prompt.</summary>
    Heartbeat,

    /// <summary>The room is idle with unfinished work: ask the team to continue.</summary>
    Nudge,

    /// <summary>The last bot message needs the human (<c>NEEDS-USER:</c>); nothing is sent.</summary>
    Blocked,

    /// <summary>The room stalled again and again; the nudge budget is spent, so the human is told once.</summary>
    NeedsAttention
}

public sealed record AutomationMessage(string Role, string Content, DateTimeOffset At);

/// <summary>
/// Keeps rooms moving without the human: a scheduled heartbeat prompt (repository check) and a watchdog for rooms that
/// went quiet between runs (the in-run watchdog of issue #96 only covers stalls inside a run). State lives in the
/// message history, so nothing is added to the schema.
/// Conventions for the bots: a reply starting with <c>IDLE:</c> means "nothing left to do", one starting with
/// <c>NEEDS-USER:</c> means "only the human can unblock this".
/// </summary>
public static class RoomAutomation
{
    public const string HeartbeatPrefix = "[heartbeat]";
    public const string WatchdogPrefix = "[watchdog]";
    public const string IdleMarker = "IDLE:";
    public const string NeedsUserMarker = "NEEDS-USER:";

    /// <summary>Replaced by the minutes the room has been idle, so a custom text can still state the fact (issue 581).</summary>
    public const string IdleMinutesPlaceholder = "{idle}";

    private static readonly TimeSpan MinIdleBeforeHeartbeat = TimeSpan.FromMinutes(1);

    public static string HeartbeatMessage(RoomAutomationRoom room) => $"{HeartbeatPrefix} {room.HeartbeatPrompt}";

    /// <summary>
    /// The watchdog text of <paramref name="room"/> (or the default) with the idle minutes filled in. The
    /// "[watchdog]" prefix stays app-added, because Decide counts those lines to budget the nudges.
    /// </summary>
    public static string NudgeMessage(RoomAutomationRoom room, TimeSpan idle)
    {
        var text = string.IsNullOrWhiteSpace(room.WatchdogMessage) ? RoomAutomationOptions.DefaultWatchdogMessage : room.WatchdogMessage;
        var minutes = (int)idle.TotalMinutes;
        // A custom text that dropped the placeholder loses the number, not the nudge: the room's own wording wins,
        // so an admin who writes a short "wake up" line gets exactly that line.
        return text.Contains(IdleMinutesPlaceholder, StringComparison.Ordinal)
            ? $"{WatchdogPrefix} {text.Replace(IdleMinutesPlaceholder, minutes.ToString(System.Globalization.CultureInfo.InvariantCulture))}"
            : $"{WatchdogPrefix} {text}";
    }


    /// <param name="newestFirst">Recent room messages, newest first.</param>
    /// <param name="endpointUnavailable">The room's LLM endpoint is down: silence is an outage, not a stall.</param>
    public static AutomationAction Decide(
        RoomAutomationRoom room,
        DateTimeOffset now,
        bool runActive,
        IReadOnlyList<AutomationMessage> newestFirst,
        bool endpointUnavailable = false)
    {
        if (runActive)
        {
            return AutomationAction.None;
        }

        // Issue #1061: a room created with the heartbeat switched on has no history at all, and the settings page
        // promises the job "runs without waiting for a message". An empty transcript is not "nothing to do", so the
        // first heartbeat is due on the next tick. The watchdog still stays silent: with no messages there is no
        // unfinished work to nudge, and no bot reply that could be blocked or idling.
        if (newestFirst.Count == 0)
        {
            return room.HeartbeatMinutes > 0 && !endpointUnavailable
                ? AutomationAction.Heartbeat
                : AutomationAction.None;
        }

        var last = newestFirst[0];
        var fromBot = IsBot(last);
        if (fromBot && NeedsUser(last.Content))
        {
            return AutomationAction.Blocked;
        }

        // While the endpoint is down every prompt would fail, and the watchdog would spend the nudge budget and page
        // the human for a failure they cannot fix. LlmOutageRecoveryService resumes the room when the endpoint answers.
        if (endpointUnavailable)
        {
            return AutomationAction.None;
        }

        var idle = now - last.At;

        if (room.HeartbeatMinutes > 0 && idle >= MinIdleBeforeHeartbeat)
        {
            var lastHeartbeat = newestFirst.FirstOrDefault(m => m.Content.StartsWith(HeartbeatPrefix, StringComparison.Ordinal));
            if (lastHeartbeat is null || now - lastHeartbeat.At >= TimeSpan.FromMinutes(room.HeartbeatMinutes))
            {
                return AutomationAction.Heartbeat;
            }
        }

        if (room.StallMinutes > 0 &&
            idle >= TimeSpan.FromMinutes(room.StallMinutes) &&
            !(fromBot && last.Content.Contains(IdleMarker, StringComparison.OrdinalIgnoreCase)))
        {
            var windowStart = now - TimeSpan.FromHours(room.WindowHours);
            var nudges = newestFirst.Count(m => m.At >= windowStart && m.Content.StartsWith(WatchdogPrefix, StringComparison.Ordinal));
            return nudges >= room.MaxNudgesPerWindow ? AutomationAction.NeedsAttention : AutomationAction.Nudge;
        }

        return AutomationAction.None;
    }

    /// <summary>
    /// Whether a bot reply asks for the user. Bots often write a line before the marker, so its position does not
    /// matter. The same answer pauses the room and notifies the user: a room must never stop without saying so.
    /// </summary>
    public static bool NeedsUser(string content) => content.Contains(NeedsUserMarker, StringComparison.OrdinalIgnoreCase);

    /// <summary>The request itself: the text after the marker.</summary>
    public static string NeedsUserRequest(string content) =>
        content[(content.IndexOf(NeedsUserMarker, StringComparison.OrdinalIgnoreCase) + NeedsUserMarker.Length)..].Trim();

    private static bool IsBot(AutomationMessage message) =>
        string.Equals(message.Role, "assistant", StringComparison.OrdinalIgnoreCase);
}

public sealed class RoomAutomationService(
    IServiceScopeFactory scopeFactory,
    InMemoryRunRegistry runRegistry,
    LlmOutageRegistry outages,
    IConfiguration configuration,
    ILogger<RoomAutomationService> logger,
    TimeProvider? timeProvider = null) : BackgroundService
{
    private const int HistoryWindow = 200;

    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly ConcurrentDictionary<Guid, byte> _inFlight = new();
    private readonly ConcurrentDictionary<Guid, (AutomationAction Action, Guid MessageId)> _reported = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var options = RoomAutomationOptions.Read(configuration);
        if (!options.Enabled)
        {
            return;
        }

        logger.LogInformation("Room automation is on for {Count} room(s).", options.Rooms.Count);
        using var timer = new PeriodicTimer(options.TickInterval, _time);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            // A room the UI turned on but appsettings never listed has to be ticked too, otherwise a switch that
            // reads as enabled would do nothing until the next restart (issue 559).
            foreach (var room in options.Rooms.Concat(await OverriddenRoomsAsync(options, stoppingToken)))
            {
                try
                {
                    await TickRoomAsync(room, stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "Room automation failed for '{Room}'.", room.Name);
                }
            }
        }
    }

    /// <summary>
    /// Rooms that appsettings never listed but a per-room override turned on. Both jobs off is a no-op for
    /// <see cref="RoomAutomation.Decide"/>, so an override of a configured room is never added twice here.
    /// </summary>
    private async Task<IReadOnlyList<RoomAutomationRoom>> OverriddenRoomsAsync(RoomAutomationOptions options, CancellationToken ct)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
            // For a room appsettings never listed, Resolve only turns a job on when the override says true explicitly.
            var enabled = (await RoomAutomationOverride.LoadAllAsync(db, ct))
                .Where(stored => stored.Value.HeartbeatEnabled == true || stored.Value.WatchdogEnabled == true)
                .Select(stored => stored.Key)
                .ToHashSet();
            if (enabled.Count == 0)
            {
                return [];
            }

            var configuredNames = options.Rooms.Select(r => r.Name.ToLowerInvariant()).ToHashSet();
            var rooms = await db.ChatRooms.AsNoTracking()
                .Where(r => !r.IsArchived && !r.IsDirect && enabled.Contains(r.Id))
                .Select(r => r.Name)
                .ToListAsync(ct);

            return rooms
                .Where(name => !configuredNames.Contains(name.ToLowerInvariant()))
                .Select(RoomAutomationOverride.OffBase)
                .ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Room automation could not read the per-room overrides; using appsettings only.");
            return [];
        }
    }

    internal async Task TickRoomAsync(RoomAutomationRoom config, CancellationToken ct)
    {
        Guid roomId;
        RoomAutomationRoom room;
        List<(Guid Id, AutomationMessage Message)> recent;
        await using (var scope = scopeFactory.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
            var row = await db.ChatRooms.AsNoTracking()
                .Where(r => !r.IsArchived && !r.IsDirect && r.Name.ToLower() == config.Name.ToLower())
                .Select(r => new { r.Id })
                .FirstOrDefaultAsync(ct);
            if (row is null)
            {
                return;
            }

            roomId = row.Id;
            // Read the stored override on every tick, so turning a switch in the room settings takes effect without
            // a restart (issue 559). A damaged or missing row keeps the appsettings values.
            room = RoomAutomationOverride.Resolve(config, await RoomAutomationOverride.LoadAsync(db, roomId, ct)) ?? config;
            var rows = await db.ChatMessages.AsNoTracking()
                .Where(m => m.ChatRoomId == roomId && m.Role != "system")
                .OrderByDescending(m => m.CreatedAt)
                .Take(HistoryWindow)
                .Select(m => new { m.Id, m.Role, m.Content, m.CreatedAt })
                .ToListAsync(ct);
            recent = rows.Select(r => (r.Id, new AutomationMessage(r.Role, r.Content, r.CreatedAt))).ToList();
        }

        var now = _time.GetUtcNow();
        // A room whose run is waiting on a dead endpoint is not stalled: reusing the recovery registry keeps one
        // source of truth and stops the watchdog from spending the nudge budget while nothing can answer.
        var endpointUnavailable = outages.Enabled && outages.TryGet(roomId, out _);
        var action = RoomAutomation.Decide(
            room, now, runRegistry.IsRunActive(roomId) || _inFlight.ContainsKey(roomId), recent.Select(r => r.Message).ToList(),
            endpointUnavailable);

        switch (action)
        {
            case AutomationAction.None:
                _reported.TryRemove(roomId, out _);
                return;
            case AutomationAction.Blocked or AutomationAction.NeedsAttention:
                var lastId = recent[0].Id;
                if (!_reported.TryGetValue(roomId, out var seen) || seen != (action, lastId))
                {
                    _reported[roomId] = (action, lastId);
                    logger.LogWarning(
                        action == AutomationAction.Blocked
                            ? "Room '{Room}' is waiting for the human (NEEDS-USER)."
                            : "Room '{Room}' keeps stalling; the nudge budget is spent. It needs the human.",
                        config.Name);
                }

                return;
        }

        var message = action == AutomationAction.Heartbeat
            ? RoomAutomation.HeartbeatMessage(room)
            : RoomAutomation.NudgeMessage(room, now - recent[0].Message.At);
        logger.LogInformation("Room automation: {Action} in '{Room}'.", action, config.Name);
        _ = RunAsync(roomId, message, ct);
    }

    private async Task RunAsync(Guid roomId, string message, CancellationToken ct)
    {
        if (!_inFlight.TryAdd(roomId, 0))
        {
            return;
        }

        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var orchestrator = scope.ServiceProvider.GetRequiredService<IGroupChatOrchestrator>();
            await foreach (var _ in orchestrator.RunRoomTurnAsync(roomId, message, ct))
            {
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Automated run in room {RoomId} failed.", roomId);
        }
        finally
        {
            _inFlight.TryRemove(roomId, out _);
        }
    }
}
