using System.Data.Common;
using Asterly.Api.Orchestration;
using Microsoft.EntityFrameworkCore;

namespace Asterly.Api.Data;

/// <summary>Rows deleted by one chat-retention run (#597); counts only, never content.</summary>
public readonly record struct ChatPurgeResult(int MessagesDeleted, int ChunksDeleted, int RoomsSkipped);

/// <summary>Online SQLite backups and retention for the audit log (#114) and chat history (#597).</summary>
public static class DatabaseMaintenance
{
    public const int BackupsToKeep = 10;
    public const int DefaultAuditRetentionDays = 180;

    /// <summary>Chat history is kept forever unless the operator sets <c>Chat:RetentionDays</c> (#597).</summary>
    public const int DefaultChatRetentionDays = 0;

    internal static string? FindNewestBackupPath(string? dataSource)
    {
        if (string.IsNullOrWhiteSpace(dataSource) ||
            dataSource.Contains(":memory:", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var backupDirectory = Path.GetFullPath(dataSource) + ".backups";
        if (!Directory.Exists(backupDirectory))
        {
            return null;
        }

        return Directory.EnumerateFiles(backupDirectory, "*.db")
            .Select(path => new FileInfo(path))
            .OrderByDescending(file => file.LastWriteTimeUtc)
            .ThenByDescending(file => file.Name, StringComparer.Ordinal)
            .Select(file => file.FullName)
            .FirstOrDefault();
    }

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

    /// <summary>
    /// Deletes chat messages and the room memory derived from them that are older than
    /// <paramref name="retentionDays"/>; 0 or less keeps everything. Rooms in
    /// <paramref name="activeRoomIds"/> are left alone entirely, so a run cannot have the transcript it is
    /// reading changed under it. One audit entry records the counts and the cutoff, never any message content.
    /// </summary>
    public static async Task<ChatPurgeResult> PurgeChatAsync(
        AsterlyDbContext db,
        int retentionDays,
        DateTimeOffset now,
        IReadOnlyCollection<Guid> activeRoomIds,
        CancellationToken ct)
    {
        if (retentionDays <= 0)
        {
            return new ChatPurgeResult(0, 0, 0);
        }

        var cutoff = now.AddDays(-retentionDays);
        var candidateRooms = await db.ChatMessages
            .Where(m => m.CreatedAt < cutoff)
            .Select(m => m.ChatRoomId)
            .Distinct()
            .ToListAsync(ct);
        var active = activeRoomIds.ToHashSet();
        var skipped = candidateRooms.Count(active.Contains);
        var rooms = candidateRooms.Where(id => !active.Contains(id)).ToList();
        if (rooms.Count == 0)
        {
            return new ChatPurgeResult(0, 0, skipped);
        }

        var messages = await db.ChatMessages
            .Where(m => m.CreatedAt < cutoff && rooms.Contains(m.ChatRoomId))
            .ExecuteDeleteAsync(ct);
        var chunks = await db.RoomMemoryChunks
            .Where(c => c.CreatedAt < cutoff && rooms.Contains(c.ChatRoomId))
            .ExecuteDeleteAsync(ct);

        // A summary is derived text: a room left with no messages must not keep quoting deleted ones.
        var stillHasMessages = await db.ChatMessages
            .Where(m => rooms.Contains(m.ChatRoomId))
            .Select(m => m.ChatRoomId)
            .Distinct()
            .ToListAsync(ct);
        var emptied = rooms.Except(stillHasMessages).ToList();
        if (emptied.Count > 0)
        {
            chunks += await db.RoomMemoryChunks
                .Where(c => emptied.Contains(c.ChatRoomId))
                .ExecuteDeleteAsync(ct);
            await db.ChatRooms
                .Where(r => emptied.Contains(r.Id))
                .ExecuteUpdateAsync(s => s
                    .SetProperty(r => r.MemorySummary, string.Empty)
                    .SetProperty(r => r.CompactedThroughCreatedAt, (DateTimeOffset?)null), ct);
        }

        if (messages + chunks > 0)
        {
            db.AuditEntries.Add(AuditLog.Create(
                "chat.purge",
                roomId: null,
                botName: null,
                target: "chat",
                outcome: "succeeded",
                detail: $"{messages} messages and {chunks} memory chunks older than {cutoff:yyyy-MM-dd HH:mm} UTC "
                    + $"were deleted from {rooms.Count} rooms; {skipped} rooms with an active run were skipped.",
                actor: AuditLog.SystemActor));
            await db.SaveChangesAsync(ct);
        }

        return new ChatPurgeResult(messages, chunks, skipped);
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
