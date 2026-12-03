using System.Net;
using MAFBot.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace MAFBot.Api.Endpoints;

/// <summary>
/// Key-value app settings with GET/PUT support. Used for keep-away and other runtime flags.
/// </summary>
public static class AppSettingsApi
{
    public const string KeepAwayEnabledKey = "keep_away_enabled";

    public static void MapAppSettingsApi(this IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/app-settings", async (MafBotDbContext db, CancellationToken ct) =>
        {
            var settings = await db.AppSettings
                .AsNoTracking()
                .ToDictionaryAsync(s => s.Key, s => s.Value, ct);
            return Results.Ok(settings);
        });

        routes.MapPut("/api/app-settings", async (UpdateAppSettingsRequest request, MafBotDbContext db, CancellationToken ct) =>
        {
            if (request.Settings is null || request.Settings.Count == 0)
                return Results.BadRequest("Settings payload must contain at least one key/value pair.");

            // Validate keys to prevent SQL injection via key name (though EF parameterizes values)
            foreach (var kvp in request.Settings)
            {
                if (string.IsNullOrWhiteSpace(kvp.Key) || kvp.Key.Length > 100)
                    return Results.BadRequest($"Invalid setting key: '{kvp.Key}'.");
            }

            using var transaction = await db.Database.BeginTransactionAsync(ct);
            try
            {
                foreach (var kvp in request.Settings)
                {
                    var existing = await db.AppSettings
                        .FirstOrDefaultAsync(s => s.Key == kvp.Key, ct);
                    if (existing is not null)
                    {
                        existing.Value = kvp.Value ?? string.Empty;
                        existing.UpdatedAt = DateTimeOffset.UtcNow;
                    }
                    else
                    {
                        db.AppSettings.Add(new AppSetting
                        {
                            Key = kvp.Key,
                            Value = kvp.Value ?? string.Empty,
                            UpdatedAt = DateTimeOffset.UtcNow
                        });
                    }
                }
                await db.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);
            }
            catch
            {
                await transaction.RollbackAsync(ct);
                throw;
            }

            return Results.Ok();
        });

        routes.MapDelete("/api/app-settings/{key}", async (string key, MafBotDbContext db, CancellationToken ct) =>
        {
            var setting = await db.AppSettings.FirstOrDefaultAsync(s => s.Key == key, ct);
            if (setting is null)
                return Results.NotFound();
            db.AppSettings.Remove(setting);
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        });
    }
}

internal sealed record UpdateAppSettingsRequest(IReadOnlyDictionary<string, string?> Settings);
