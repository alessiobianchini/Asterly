using Asterly.Api.Data;
using Asterly.Api.Orchestration;
using Microsoft.EntityFrameworkCore;

namespace Asterly.Api.Endpoints;

/// <summary>
/// Global settings. <see cref="AutomationEnabled"/> is the app-wide master switch ("Automation:Enabled"), read from
/// configuration because it has no runtime writer; the room header uses it to say "paused app-wide" (#576).
/// <see cref="LockedKeys"/> and <see cref="ApprovalEffectiveMinimumPolicy"/> are what #830 renders as "managed": the
/// keys an administrator pinned against the user, and the floor a bot run is actually clamped to. Both are derived
/// from configuration and never stored. An empty <see cref="LockedKeys"/> is always serialized as the honest "nothing
/// is locked" answer, so the UI needs no null branch; a settings request that fails stays an error client-side instead
/// of a DTO that would read as unlocked.
/// </summary>
public sealed record AppSettingsDto(bool KeepAwakeEnabled, bool AutomationEnabled)
{
    /// <summary>Configuration keys that are not the local user's to change (<see cref="LockedSettings"/>).</summary>
    public IReadOnlyList<string> LockedKeys { get; init; } = LockedSettings.None.Keys;

    /// <summary>
    /// The approval floor that applies to a run, or null when this install has no floor at all. The bot dropdown shows
    /// this instead of the stored row, so the screen agrees with what the run does (#679, #829).
    /// </summary>
    public ApprovalPolicy? ApprovalEffectiveMinimumPolicy { get; init; }

    /// <summary>
    /// The MCP commands the organization allows, or null when the allowlist is not locked (#930). The plugin editor
    /// uses it to warn before a save the server would refuse; an empty list is a real answer ("no stdio command"),
    /// which is why it is null-vs-list and not an optional-with-default.
    /// </summary>
    public IReadOnlyList<string>? McpAllowedCommands { get; init; }

    /// <summary>
    /// Whether this install also refuses MCP endpoints on loopback or private addresses (#942). Derived server-side
    /// from the same resolver enforcement uses, so the editor's sentence and the save's 400 cannot disagree. False
    /// wherever no command list is locked, which is what makes the new rule invisible on an unrestricted install.
    /// </summary>
    public bool McpEgressRestricted { get; init; }
}

/// <summary>Request body of PUT: the field is nullable so a missing or misspelled one is a 400, not "false" (#293).</summary>
public sealed record AppSettingsRequest(bool? KeepAwakeEnabled);

/// <summary>In-process change signal so a host (the desktop tray) can react to settings saved through the API.</summary>
public sealed class AppSettingsNotifier
{
    public event Action<AppSettingsDto>? Changed;

    internal void Raise(AppSettingsDto settings) => Changed?.Invoke(settings);
}

/// <summary>Global application settings, stored as key/value rows in <c>AppSettings</c>.</summary>
public static class AppSettingsApi
{
    private const string KeepAwakeEnabledKey = "keep_awake_enabled";

    public static void MapAppSettingsApi(this IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/app-settings", (IServiceProvider services, CancellationToken ct) => ReadAsync(services, ct));

        routes.MapPut("/api/app-settings", async (
            AppSettingsRequest request, AsterlyDbContext db, AppSettingsNotifier notifier, IConfiguration configuration,
            LockedSettings locked, HttpContext httpContext, CancellationToken ct) =>
        {
            if (request.KeepAwakeEnabled is not bool keepAwake)
            {
                return Results.BadRequest(new { error = "keepAwakeEnabled is required." });
            }

            var row = await db.AppSettings.FindAsync([KeepAwakeEnabledKey], ct);
            if (row is null)
            {
                row = new AppSetting { Key = KeepAwakeEnabledKey };
                db.AppSettings.Add(row);
            }

            // Issue 583: keep-awake changes when the machine wakes to run rooms, so it is audited like the rest
            // of the configuration. The entry is added before the value is overwritten, hence the snapshot first.
            var beforeSetting = ConfigAudit.Snapshot(row);
            row.Value = keepAwake ? "true" : "false";
            row.UpdatedAt = DateTimeOffset.UtcNow;
            db.AuditEntries.Add(ConfigAudit.Change(
                "appsettings.updated", KeepAwakeEnabledKey,
                beforeSetting, ConfigAudit.Snapshot(row), httpContext));
            await db.SaveChangesAsync(ct);
            var saved = WithLocked(new AppSettingsDto(keepAwake, AutomationEnabledOf(configuration)), locked);
            notifier.Raise(saved);
            return Results.Ok(saved);
        });
    }

    public static async Task<AppSettingsDto> ReadAsync(IServiceProvider services, CancellationToken ct)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
        var keepAwake = await db.AppSettings.AsNoTracking()
            .Where(s => s.Key == KeepAwakeEnabledKey)
            .Select(s => s.Value)
            .FirstOrDefaultAsync(ct);
        return WithLocked(
            new AppSettingsDto(keepAwake == "true", AutomationEnabledOf(scope.ServiceProvider.GetService<IConfiguration>())),
            scope.ServiceProvider.GetRequiredService<LockedSettings>());
    }

    /// <summary>
    /// The locked answers belong to the startup capture, not to a live configuration read: a live read would call a
    /// value that only appsettings.user.json mentions a lock, which is a pill the user can lift by editing the file.
    /// Both fields sit after the legacy ones, so an old consumer keeps deserializing the same positional record.
    /// </summary>
    private static AppSettingsDto WithLocked(AppSettingsDto dto, LockedSettings locked) =>
        dto with
        {
            LockedKeys = locked.Keys,
            ApprovalEffectiveMinimumPolicy = locked.MinimumPolicy,
            McpAllowedCommands = locked.McpAllowedCommands,
            McpEgressRestricted = locked.McpEgressRestricted,
        };

    /// <summary>The master switch lives in configuration, not in the settings table: it has no runtime writer (#576).</summary>
    private static bool AutomationEnabledOf(IConfiguration? configuration) =>
        RoomAutomationOptions.Read(configuration).Enabled;
}
