using System.Data.Common;
using Microsoft.EntityFrameworkCore;

namespace Asterly.Api.Data;

/// <summary>Online SQLite backups and audit-log retention (#114).</summary>
public static class DatabaseMaintenance
{
    public const int BackupsToKeep = 10;
    public const int DefaultAuditRetentionDays = 180;

    /// <summary>
    /// Writes a consistent copy with <c>VACUUM INTO</c> (safe while the app runs in WAL mode, unlike a file copy)
    /// to <c>&lt;db&gt;.backups</c>, readable only by the current user, keeping the newest <paramref name="keep"/>
    /// backups with the same label. Returns null for in-memory databases.
    /// </summary>
    public static async Task<string?> BackupAsync(DbConnection conn, string label, int keep, CancellationToken ct)
    {
        var dataSource = conn.DataSource;
        if (string.IsNullOrWhiteSpace(dataSource) || dataSource.Contains(":memory:", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var dbPath = Path.GetFullPath(dataSource);
        var backupDir = dbPath + ".backups";
        RestrictedDirectory.Ensure(backupDir);
        var prefix = $"{Path.GetFileNameWithoutExtension(dbPath)}-{label}-";
        var backupPath = Path.Combine(backupDir, $"{prefix}{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}.db");

        var shouldClose = conn.State != System.Data.ConnectionState.Open;
        if (shouldClose) await conn.OpenAsync(ct);
        try
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "VACUUM INTO $path;";
            var parameter = cmd.CreateParameter();
            parameter.ParameterName = "$path";
            parameter.Value = backupPath;
            cmd.Parameters.Add(parameter);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            if (shouldClose) await conn.CloseAsync();
        }

        RestrictedDirectory.RestrictFile(backupPath);
        foreach (var old in Directory.GetFiles(backupDir, prefix + "*.db").Order(StringComparer.Ordinal).SkipLast(keep))
        {
            File.Delete(old);
        }

        return backupPath;
    }

    /// <summary>Deletes audit entries older than <paramref name="retentionDays"/>; 0 or less keeps everything.</summary>
    public static Task<int> PurgeAuditAsync(AsterlyDbContext db, int retentionDays, DateTimeOffset now, CancellationToken ct)
    {
        if (retentionDays <= 0)
        {
            return Task.FromResult(0);
        }

        var cutoff = now.AddDays(-retentionDays);
        return db.AuditEntries.Where(a => a.CreatedAt < cutoff).ExecuteDeleteAsync(ct);
    }

    public static IEndpointRouteBuilder MapSystemBackupEndpoint(this IEndpointRouteBuilder routes)
    {
        routes.MapPost("/api/system/backup", async (AsterlyDbContext db, CancellationToken ct) =>
        {
            var path = await BackupAsync(db.Database.GetDbConnection(), "backup", BackupsToKeep, ct);
            return path is null
                ? Results.Problem("The database is in memory; nothing to back up.", statusCode: StatusCodes.Status409Conflict)
                : Results.Ok(new { path, sizeBytes = new FileInfo(path).Length });
        });
        return routes;
    }
}

/// <summary>Applies <c>Audit:RetentionDays</c> (default 180, 0 = keep forever) once a day.</summary>
internal sealed class AuditRetentionService(
    IServiceScopeFactory scopeFactory,
    IConfiguration configuration,
    TimeProvider timeProvider,
    ILogger<AuditRetentionService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var retentionDays = configuration.GetValue("Audit:RetentionDays", DatabaseMaintenance.DefaultAuditRetentionDays);
        if (retentionDays <= 0)
        {
            return;
        }

        using var timer = new PeriodicTimer(TimeSpan.FromDays(1), timeProvider);
        do
        {
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
                var deleted = await DatabaseMaintenance.PurgeAuditAsync(db, retentionDays, timeProvider.GetUtcNow(), stoppingToken);
                if (deleted > 0)
                {
                    logger.LogInformation("Audit retention removed {Count} entries older than {Days} days.", deleted, retentionDays);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Audit retention failed; will retry tomorrow.");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
