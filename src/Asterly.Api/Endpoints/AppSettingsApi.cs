using Asterly.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Asterly.Api.Endpoints;

public sealed record AppSettingsDto(bool KeepAwakeEnabled);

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
            AppSettingsRequest request, AsterlyDbContext db, AppSettingsNotifier notifier, CancellationToken ct) =>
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

            row.Value = keepAwake ? "true" : "false";
            row.UpdatedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(ct);
            var saved = new AppSettingsDto(keepAwake);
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
        return new AppSettingsDto(keepAwake == "true");
    }
}
