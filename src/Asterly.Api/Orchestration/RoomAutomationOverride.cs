using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Asterly.Api.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Asterly.Api.Orchestration;

/// <summary>
/// A user's per-room change to the automation settings that <see cref="RoomAutomationOptions"/> reads from
/// configuration ("Automation:Rooms"). Stored as one JSON row per room in <c>AppSettings</c>, so no schema change
/// is needed and the value survives upgrades (issue 559). A field left null keeps the configured value.
/// </summary>
/// <param name="HeartbeatEnabled">Null = inherit: the heartbeat runs when the configured interval is above 0.</param>
/// <param name="HeartbeatMinutes">Null = inherit the configured interval; ignored while <see cref="HeartbeatEnabled"/> is false.</param>
/// <param name="WatchdogEnabled">Null = inherit: the watchdog runs when the configured stall is above 0.</param>
/// <param name="StallMinutes">Null = inherit the configured stall; ignored while <see cref="WatchdogEnabled"/> is false.</param>
/// <param name="HeartbeatPrompt">Null = inherit the configured prompt; blank means "no text chosen" (issue 581).</param>
/// <param name="WatchdogMessage">Null = inherit the configured watchdog text; blank means "no text chosen".</param>
public sealed record RoomAutomationOverride(
    bool? HeartbeatEnabled,
    int? HeartbeatMinutes,
    bool? WatchdogEnabled,
    int? StallMinutes,
    string? HeartbeatPrompt = null,
    string? WatchdogMessage = null)
{
    /// <summary>Interval used when a switch is turned on for a room that appsettings never configured.</summary>
    public const int DefaultHeartbeatMinutes = 30;
    public const int DefaultStallMinutes = 10;
    public const int MinIntervalMinutes = 1;
    public const int MaxIntervalMinutes = 1440;

    /// <summary>
    /// Ceiling for the heartbeat/watchdog texts. They are posted into the room history and straight into the LLM
    /// context, so an unbounded field is an unbounded prompt; the settings form shows the same number (issue 581).
    /// </summary>
    public const int MaxTextLength = 4000;

    private const string KeyPrefix = "automation_override:";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    public static string KeyFor(Guid roomId) => KeyPrefix + roomId.ToString("N");

    public static Guid? RoomIdFor(string key) =>
        key.StartsWith(KeyPrefix, StringComparison.Ordinal)
        && Guid.TryParse(key[KeyPrefix.Length..], out var roomId)
            ? roomId
            : null;

    /// <summary>
    /// 0 is not a legal interval, and is what a job that is switched off reports, so it means "no interval chosen":
    /// the value is dropped and Resolve inherits the configured one or falls back to the default. Without this, a
    /// switch turned on in a room that never ran the job would read as "on" while firing never.
    /// </summary>
    public static RoomAutomationOverride WithUnsetIntervals(RoomAutomationOverride stored) => stored with
    {
        HeartbeatMinutes = stored.HeartbeatMinutes == 0 ? null : stored.HeartbeatMinutes,
        StallMinutes = stored.StallMinutes == 0 ? null : stored.StallMinutes,
    };

    /// <summary>
    /// The stored form of a request: unset intervals and blank text both mean "nothing chosen", so neither is kept
    /// and <see cref="Resolve"/> inherits instead. A room saved with an emptied prompt must keep sending the default
    /// text rather than posting nothing (issue 581).
    /// </summary>
    public static RoomAutomationOverride Normalized(RoomAutomationOverride stored)
    {
        var withIntervals = WithUnsetIntervals(stored);
        return withIntervals with
        {
            HeartbeatPrompt = Unset(withIntervals.HeartbeatPrompt),
            WatchdogMessage = Unset(withIntervals.WatchdogMessage),
        };
    }

    /// <summary>
    /// The text a save leaves behind: null in the request means "the client did not speak about it", so the stored
    /// text survives; a blank one means "restore the default", which is no text at all.
    /// </summary>
    public static string? MergeText(string? requested, string? stored) =>
        requested is null ? stored : Unset(requested);

    private static string? Unset(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    /// <summary>False when the row would change nothing, so an untouched room keeps its appsettings values.</summary>
    public bool IsEmpty =>
        HeartbeatEnabled is null && HeartbeatMinutes is null && WatchdogEnabled is null && StallMinutes is null
        && HeartbeatPrompt is null && WatchdogMessage is null;

    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

    /// <summary>Null when the row is missing, blank or unreadable: a damaged row must not switch a room off.</summary>
    public static RoomAutomationOverride? FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            var stored = JsonSerializer.Deserialize<RoomAutomationOverride>(json, JsonOptions);
            // Normalise on read as well, so a row written before 0 meant "unset" cannot read as "on, never fires".
            if (stored is null)
            {
                return null;
            }

            stored = Normalized(stored);
            return stored.IsEmpty ? null : stored;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// The room the automation actually runs: <paramref name="configured"/> from appsettings, with the user's
    /// <paramref name="stored"/> override on top. A null result means the room is not under automation at all.
    /// </summary>
    public static RoomAutomationRoom? Resolve(RoomAutomationRoom? configured, RoomAutomationOverride? stored)
    {
        if (stored is null)
        {
            return configured;
        }

        // A room appsettings never listed is off until the user turns a switch on, so nothing starts nudging a room
        // that was only opened in the settings form. A configured room keeps its own values until it is changed.
        var baseRoom = configured ?? OffBase(string.Empty);

        // Changing only an interval turns the job on: a room appsettings never listed has nothing to inherit, and
        // "every 20 minutes" cannot mean "off". An explicit switch still wins, including an explicit off.
        var heartbeatMinutes = (stored.HeartbeatEnabled ?? (stored.HeartbeatMinutes ?? baseRoom.HeartbeatMinutes) > 0)
            ? stored.HeartbeatMinutes ?? (baseRoom.HeartbeatMinutes > 0 ? baseRoom.HeartbeatMinutes : DefaultHeartbeatMinutes)
            : 0;
        var stallMinutes = (stored.WatchdogEnabled ?? (stored.StallMinutes ?? baseRoom.StallMinutes) > 0)
            ? stored.StallMinutes ?? (baseRoom.StallMinutes > 0 ? baseRoom.StallMinutes : DefaultStallMinutes)
            : 0;

        return baseRoom with
        {
            HeartbeatMinutes = heartbeatMinutes,
            StallMinutes = stallMinutes,
            // Text follows the same inherit rule as the intervals: a room that chose none keeps what appsettings or
            // the app default says, so clearing a field restores the default instead of sending nothing.
            HeartbeatPrompt = stored.HeartbeatPrompt ?? baseRoom.HeartbeatPrompt,
            WatchdogMessage = stored.WatchdogMessage ?? baseRoom.WatchdogMessage ?? RoomAutomationOptions.DefaultWatchdogMessage,
        };
    }

    /// <summary>
    /// A room with no automation of its own: both jobs off, the shared prompts and nudge budget. Used as the base an
    /// override turns on, so a room appsettings never listed behaves exactly like one configured with 0 intervals.
    /// </summary>
    public static RoomAutomationRoom OffBase(string name) => new(
        Name: name,
        HeartbeatMinutes: 0,
        HeartbeatPrompt: RoomAutomationOptions.DefaultHeartbeatPrompt,
        StallMinutes: 0,
        MaxNudgesPerWindow: 6,
        WindowHours: 6,
        WatchdogMessage: RoomAutomationOptions.DefaultWatchdogMessage);

    /// <summary>The user-visible state of one room: the effective intervals, so a quiet room explains itself.</summary>
    public static RoomAutomationView View(RoomAutomationRoom? room) => room is null
        ? new RoomAutomationView(false, 0, false, 0)
        : new RoomAutomationView(room.HeartbeatMinutes > 0, room.HeartbeatMinutes, room.StallMinutes > 0, room.StallMinutes);

    /// <summary>The state with the text the jobs will send, so the settings form can prefill what is in effect.</summary>
    public static RoomAutomationStateView State(RoomAutomationRoom? room) => room is null
        ? new RoomAutomationStateView(false, 0, false, 0, RoomAutomationOptions.DefaultHeartbeatPrompt, RoomAutomationOptions.DefaultWatchdogMessage)
        : new RoomAutomationStateView(
            room.HeartbeatMinutes > 0, room.HeartbeatMinutes, room.StallMinutes > 0, room.StallMinutes,
            string.IsNullOrWhiteSpace(room.HeartbeatPrompt) ? RoomAutomationOptions.DefaultHeartbeatPrompt : room.HeartbeatPrompt,
            string.IsNullOrWhiteSpace(room.WatchdogMessage) ? RoomAutomationOptions.DefaultWatchdogMessage : room.WatchdogMessage);

    /// <summary>Loads one room's override, or null when it was never changed.</summary>
    public static async Task<RoomAutomationOverride?> LoadAsync(AsterlyDbContext db, Guid roomId, CancellationToken ct)
        => (await LoadVersionedAsync(db, roomId, ct)).Stored;

    /// <summary>
    /// The same row read for a write: the override it encodes plus the exact text it was stored as. The text is what
    /// a conditional save compares against, so it has to be the value this request actually read and not a
    /// re-serialization of it (issue 1017).
    /// </summary>
    public static async Task<(RoomAutomationOverride? Stored, string? Value)> LoadVersionedAsync(
        AsterlyDbContext db, Guid roomId, CancellationToken ct)
    {
        var value = await db.AppSettings.AsNoTracking()
            .Where(s => s.Key == KeyFor(roomId))
            .Select(s => s.Value)
            .FirstOrDefaultAsync(ct);
        return (FromJson(value), value);
    }

    /// <summary>
    /// The tag naming a state the client was shown (issues 577, 1015). The PUT is a read-merge-write, so it has to
    /// know which state it merged into; without that, a second tab's save silently discards whatever the first one
    /// changed. The tag is derived from the effective view rather than from the stored row, because appsettings is
    /// part of that state: a row-only tag was identical before and after an edit to "Automation:Rooms", so a tab
    /// opened before the edit could save the values it had read and pin them as an override, hiding the edit for
    /// good. Deriving it keeps the tag free of any column or schema change (#113).
    /// </summary>
    public static string VersionFor(RoomAutomationStateView state) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(state, JsonOptions)))[..8]).ToLowerInvariant();

    /// <summary>Loads every override, used once per tick to find rooms that only the UI turned on.</summary>
    public static async Task<Dictionary<Guid, RoomAutomationOverride>> LoadAllAsync(AsterlyDbContext db, CancellationToken ct)
    {
        // The single-argument StartsWith: EF Core translates it (to LIKE 'prefix%'); the StringComparison.Ordinal
        // overload cannot be translated and made every tick of OverriddenRoomsAsync throw (issue 559). The keys are
        // generated here (lowercase prefix + hex GUID "N"), so collation case-folding cannot pick up anything else.
        var rows = await db.AppSettings.AsNoTracking()
            .Where(s => s.Key.StartsWith(KeyPrefix))
            .Select(s => new { s.Key, s.Value })
            .ToListAsync(ct);

        var result = new Dictionary<Guid, RoomAutomationOverride>();
        foreach (var row in rows)
        {
            if (RoomIdFor(row.Key) is Guid roomId && FromJson(row.Value) is { } stored)
            {
                result[roomId] = stored;
            }
        }

        return result;
    }

    /// <summary>Writes or clears one room's override; clearing restores the appsettings values.</summary>
    public static async Task SaveAsync(AsterlyDbContext db, Guid roomId, RoomAutomationOverride stored, CancellationToken ct)
    {
        // The unconditional path, used by callers that read nothing first; it stays as it was (issue 559).
        var key = KeyFor(roomId);
        var row = await db.AppSettings.FindAsync([key], ct);
        stored = Normalized(stored);
        if (stored.IsEmpty)
        {
            if (row is not null)
            {
                db.AppSettings.Remove(row);
            }
        }
        else if (row is null)
        {
            db.AppSettings.Add(new AppSetting { Key = key, Value = stored.ToJson(), UpdatedAt = DateTimeOffset.UtcNow });
        }
        else
        {
            row.Value = stored.ToJson();
            row.UpdatedAt = DateTimeOffset.UtcNow;
        }

        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Writes or clears one room's override, but only while the row still holds <paramref name="expectedValue"/> — the
    /// text this request read and merged into. That is what makes the read-merge-write atomic: two requests that read
    /// the same row both pass an If-Match check computed from their own read, and the second overwrites a change the
    /// first never saw (issue 1017). Returns false when the row moved, so the caller can refuse with a 409 instead of
    /// reporting a save that undid someone else's.
    /// A null <paramref name="expectedValue"/> means the read found no row, so the write may only create one; a row
    /// that appeared in between is the same lost update in the other direction.
    /// </summary>
    public static async Task<bool> TrySaveAsync(
        AsterlyDbContext db, Guid roomId, RoomAutomationOverride stored, string? expectedValue, CancellationToken ct)
    {
        var key = KeyFor(roomId);
        var normalized = Normalized(stored);
        // What a save that lands on the configured state stores is no row at all: the room follows appsettings again.
        var json = normalized.IsEmpty ? null : normalized.ToJson();

        if (json is null)
        {
            if (expectedValue is null)
            {
                // The read found no row, so a clear has nothing of its own to delete. It is not automatically right,
                // though: a save that landed in between created a row, and reporting success here would leave that
                // value in place while the caller believes the override is gone. Refusing is the honest answer
                // (issue 1017 review). The check cannot be atomic without a transaction, so it narrows the window
                // rather than closing it; the write and clear paths above do condition on a value and are exact.
                return !await db.AppSettings.AnyAsync(s => s.Key == key, ct);
            }

            return await db.AppSettings.Where(s => s.Key == key && s.Value == expectedValue)
                .ExecuteDeleteAsync(ct) == 1;
        }

        if (expectedValue is null)
        {
            // No row to condition on, so the primary key is the guard: the room can only have one override row, and
            // the second of two racing inserts is rejected rather than overwriting the first.
            var setting = new AppSetting { Key = key, Value = json, UpdatedAt = DateTimeOffset.UtcNow };
            db.AppSettings.Add(setting);
            try
            {
                await db.SaveChangesAsync(ct);
                return true;
            }
            catch (DbUpdateException ex) when (IsAlreadyPresent(ex))
            {
                // Only a unique-key collision means "someone else's save landed first". A full disk or a locked
                // database raises the same exception type, and answering 409 for those would tell the user another
                // change won when nothing did; those propagate as the 500 they are (issue 1017 review, point 1).
                // The rejected INSERT also has to leave the context, or whatever the caller saves next re-runs it,
                // collides with the winner's row again, and turns this 409 into a 500.
                db.Entry(setting).State = EntityState.Detached;
                return false;
            }
        }

        return await db.AppSettings
            .Where(s => s.Key == key && s.Value == expectedValue)
            .ExecuteUpdateAsync(target => target
                .SetProperty(s => s.Value, json)
                .SetProperty(s => s.UpdatedAt, DateTimeOffset.UtcNow), ct) == 1;
    }

    /// <summary>
    /// Whether a failed save is the one failure this path can read as "someone else wrote first": a SQLite
    /// constraint violation (SQLITE_CONSTRAINT, error 19). Anything else the same exception type carries — a full
    /// disk, a locked database, a broken connection — is not a conflict, and answering 409 for those would claim
    /// another change won when nothing did (issue 1017 review, point 1).
    /// </summary>
    private static bool IsAlreadyPresent(Exception ex)
    {
        for (Exception? current = ex; current is not null; current = current.InnerException)
        {
            if (current is SqliteException sqlite)
            {
                return sqlite.SqliteErrorCode == SqliteConstraintError;
            }
        }

        return false;
    }

    // SQLITE_CONSTRAINT, the main code every UNIQUE and PRIMARY KEY failure reports.
    private const int SqliteConstraintError = 19;
}

/// <summary>Body of GET/PUT <c>/api/rooms/{id}/automation</c>: the effective per-room automation state.</summary>
public sealed record RoomAutomationView(
    bool HeartbeatEnabled,
    int HeartbeatMinutes,
    bool WatchdogEnabled,
    int StallMinutes);

/// <summary>
/// The same state plus the text the jobs will actually send (issue 581). Kept separate from
/// <see cref="RoomAutomationView"/>, which many tests compare as a whole value, so adding the text here cannot
/// silently change what an existing comparison means.
/// </summary>
public sealed record RoomAutomationStateView(
    bool HeartbeatEnabled,
    int HeartbeatMinutes,
    bool WatchdogEnabled,
    int StallMinutes,
    string HeartbeatPrompt,
    string WatchdogMessage);

/// <summary>Body of PUT <c>/api/rooms/{id}/automation</c>; a null field keeps the configured value (issue 559).</summary>
/// <param name="HeartbeatPrompt">Null keeps the stored text; an empty string restores the default (issue 581).</param>
/// <param name="WatchdogMessage">Null keeps the stored text; an empty string restores the default (issue 581).</param>
public sealed record RoomAutomationRequest(
    bool? HeartbeatEnabled,
    int? HeartbeatMinutes,
    bool? WatchdogEnabled,
    int? StallMinutes,
    string? HeartbeatPrompt = null,
    string? WatchdogMessage = null);
