using System.Data.Common;
using Asterly.Api.Orchestration;
using Microsoft.Data.Sqlite;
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

    /// <summary>
    /// Retires the write-ahead log after an erasure (#598): <c>secure_delete</c> zeroes the pages of the main
    /// database, but the deleted bytes can still be living in <c>-wal</c> until a checkpoint. Best effort on purpose:
    /// the rows are already gone, so a busy WAL must not turn a successful delete into a failed request.
    /// Returns false when the checkpoint did not complete.
    /// </summary>
    public static async Task<bool> CheckpointAfterErasureAsync(DbConnection conn, CancellationToken ct)
    {
        try
        {
            var shouldClose = conn.State != System.Data.ConnectionState.Open;
            if (shouldClose) await conn.OpenAsync(ct);
            try
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                await cmd.ExecuteScalarAsync(ct);
            }
            finally
            {
                if (shouldClose) await conn.CloseAsync();
            }

            return true;
        }
        catch (SqliteException)
        {
            // Not in WAL mode (an in-memory test database), or another writer holds the log.
            return false;
        }
    }

    /// <summary>
    /// The <c>VACUUM INTO</c> copies that exist at one instant (#598). <see cref="Names"/> are file names inside the
    /// database's own backup folder - never full paths, and never content - and <see cref="NewestUtc"/> is the
    /// timestamp of the most recent one, which is what the confirmation shows.
    /// </summary>
    public sealed record BackupCopies(IReadOnlyList<string> Names, DateTimeOffset? NewestUtc)
    {
        public static readonly BackupCopies None = new(Array.Empty<string>(), null);
        public bool IsEmpty => Names.Count == 0;
    }

    /// <summary>
    /// Lists the backup copies of <paramref name="conn"/>'s database for the delete confirmation. Empty for
    /// in-memory databases and when the folder does not exist yet.
    /// </summary>
    public static BackupCopies ListBackupCopies(DbConnection conn)
    {
        var backupDir = BackupDirectoryOf(conn);
        if (backupDir is null || !Directory.Exists(backupDir))
        {
            return BackupCopies.None;
        }

        var copies = new DirectoryInfo(backupDir).GetFiles("*.db");
        var names = copies
            .Select(f => f.Name)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToList();
        DateTimeOffset? newest = null;
        foreach (var file in copies)
        {
            try
            {
                var written = new DateTimeOffset(file.LastWriteTimeUtc, TimeSpan.Zero);
                if (newest is null || written > newest)
                {
                    newest = written;
                }
            }
            catch (Exception ex) when (ex is FileNotFoundException or IOException or UnauthorizedAccessException)
            {
                // A copy removed between the listing and the stat only makes the reported timestamp older.
            }
        }

        return new BackupCopies(names, newest);
    }

    /// <summary>
    /// Deletes the named backup copies, which still contain what was just erased (#598). Called only when the user
    /// opted in explicitly on the confirmation, and only with the names that confirmation listed: a copy written
    /// afterwards - the operator's newest restore point - is never removed as a side effect of clearing a room.
    /// Each name is resolved inside this database's own backup folder, so nothing outside it can be targeted.
    /// A backup is the one place content survives a delete, so silently destroying it would be its own data loss.
    /// </summary>
    public static int DeleteBackupCopies(DbConnection conn, IReadOnlyList<string> names)
    {
        var backupDir = BackupDirectoryOf(conn);
        if (backupDir is null || names.Count == 0)
        {
            return 0;
        }

        var removed = 0;
        foreach (var name in names)
        {
            // Path.GetFileName on both sides: an absolute path or a traversal segment simply cannot match.
            var file = Path.GetFullPath(Path.Combine(backupDir, Path.GetFileName(name)));
            var root = Path.GetFullPath(backupDir) + Path.DirectorySeparatorChar;
            if (!file.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            try
            {
                if (File.Exists(file))
                {
                    File.Delete(file);
                    removed++;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A locked copy stays: the rows are gone from the live database and the audit counts what went.
            }
        }

        return removed;
    }

    /// <summary>The folder holding the <c>VACUUM INTO</c> copies of a database file, or null for in-memory ones.</summary>
    private static string? BackupDirectoryOf(DbConnection conn)
    {
        var dataSource = conn.DataSource;
        if (string.IsNullOrWhiteSpace(dataSource) || dataSource.Contains(":memory:", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return Path.GetFullPath(dataSource) + ".backups";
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
