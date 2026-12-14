using Asterly.Api.Data;
using Asterly.Api.Orchestration;
using Microsoft.EntityFrameworkCore;

namespace Asterly.Api.Endpoints;

/// <summary>
/// Global settings. <see cref="AutomationEnabled"/> is the app-wide master switch ("Automation:Enabled"), read from
/// configuration because it has no runtime writer; the room header uses it to say "paused app-wide" (#576).
/// </summary>
public sealed record AppSettingsDto(bool KeepAwakeEnabled, bool AutomationEnabled);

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
            AppSettingsRequest request, AsterlyDbContext db, AppSettingsNotifier notifier, IConfiguration configuration, HttpContext httpContext, CancellationToken ct) =>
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
            var saved = new AppSettingsDto(keepAwake, AutomationEnabledOf(configuration));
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
        return new AppSettingsDto(keepAwake == "true", AutomationEnabledOf(scope.ServiceProvider.GetService<IConfiguration>()));
    }

    /// <summary>The master switch lives in configuration, not in the settings table: it has no runtime writer (#576).</summary>
    private static bool AutomationEnabledOf(IConfiguration? configuration) =>
        RoomAutomationOptions.Read(configuration).Enabled;
}
