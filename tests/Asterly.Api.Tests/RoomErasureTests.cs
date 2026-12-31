using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Asterly.Api.Data;
using Asterly.Api.Endpoints;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Asterly.Api.Tests;

/// <summary>
/// Issue 598: deleting a room or clearing its history must actually erase the content, not only remove the rows.
/// Three survivors are covered here: free pages in the database file (fixed by <c>secure_delete</c> plus a WAL
/// checkpoint), the derived memory chunks that the FTS5 index copies, and the <c>VACUUM INTO</c> backup copies -
/// the last one only removable with the user's explicit, audited opt-in.
/// </summary>
public sealed class RoomErasureTests
{
    /// <summary>Every test uses its own marker, so a neighbouring database file can never make one pass.</summary>
    private static string Marker() => "erase-marker-" + Guid.NewGuid().ToString("N");

    private static (TempFolder Folder, WebApplicationFactory<Program> Factory) Host()
    {
        var folder = new TempFolder();
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.UseSetting("ConnectionStrings:DefaultConnection", $@"Data Source={Path.Combine(folder.Path, "asterly.db")}"));
        return (folder, factory);
    }

    private static async Task<(Guid RoomId, string Marker)> SeedRoomAsync(
        WebApplicationFactory<Program> factory,
        string name,
        bool withMemoryChunk = true)
    {
        var marker = Marker();
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
        var roomId = Guid.NewGuid();
        db.ChatRooms.Add(new ChatRoom { Id = roomId, Name = name, AllowedFoldersJson = "[]" });
        db.ChatMessages.Add(new ChatMessage
        {
            ChatRoomId = roomId,
            Role = "user",
            SenderName = "tester",
            Content = $"my passport number is {marker}",
            CreatedAt = DateTimeOffset.UtcNow,
        });
        if (withMemoryChunk)
        {
            // The FTS5 index keeps its own copy of this text (RoomMemoryIndex triggers), so it is a real survivor.
            db.RoomMemoryChunks.Add(new RoomMemoryChunk
            {
                ChatRoomId = roomId,
                Content = $"summary quoting {marker}",
                Tags = "[]",
                CreatedAt = DateTimeOffset.UtcNow,
            });
        }

        await db.SaveChangesAsync();
        return (roomId, marker);
    }

    /// <summary>Reads the database file and its WAL, which is where deleted bytes hide before a checkpoint.</summary>
    private static string ReadDatabaseText(string directory)
    {
        // The host is disposed but its pooled connections can still hold the file, so drain the pool and read
        // share-compatible: this checks the bytes on disk, not whether SQLite happens to be closed.
        SqliteConnection.ClearAllPools();
        var builder = new StringBuilder();
        var readMainDatabase = false;
        foreach (var file in Directory.GetFiles(directory))
        {
            var name = Path.GetFileName(file);
            var isMainDatabase = name.EndsWith(".db", StringComparison.Ordinal);
            if (!isMainDatabase && !name.EndsWith(".db-wal", StringComparison.Ordinal))
            {
                continue;
            }

            try
            {
                using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                var bytes = new byte[stream.Length];
                stream.ReadExactly(bytes);
                builder.Append(Encoding.UTF8.GetString(bytes));
                readMainDatabase |= isMainDatabase;
            }
            catch (FileNotFoundException) when (!isMainDatabase)
            {
                // Draining the pool closes the last connection, and SQLite checkpoints and deletes the sidecar from
                // that teardown, so it can disappear between the enumeration and this open (#837). That is not a
                // survivor: WAL frames are zeroed in place before they are written back (secure_delete, #598), so
                // content is either still in the sidecar or already in the main file, and both are read here.
            }
        }

        // Keeps the catch above from turning the byte check into a vacuous pass: the main file is the destination of
        // every checkpoint, so it must have been read for the returned text to mean anything.
        Assert.True(readMainDatabase, $"No database file was read in {directory}, so this cannot prove erasure.");
        return builder.ToString();
    }

    [Fact]
    public async Task EveryConnectionTurnsSecureDeleteOn()
    {
        // Without this the rows go but the pages keep the text, which is the whole bug (#598).
        using var folder = Host().Folder;
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.UseSetting("ConnectionStrings:DefaultConnection", $@"Data Source={Path.Combine(folder.Path, "asterly.db")}"));

        // The PRAGMA lives in EF's connection-open interceptor, so the connection must be opened by EF for this to
        // test what the product guarantees (#811): a raw conn.OpenAsync() bypasses the interceptor pipeline, and the
        // result then depends on whether the pool hands back a handle an earlier EF open had already set, or a fresh
        // one - which is what made this flaky. Draining the pool first forces the next EF open to be a fresh handle.
        SqliteConnection.ClearAllPools();
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
        await db.Database.OpenConnectionAsync();
        var conn = db.Database.GetDbConnection();

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA secure_delete;";
        var value = await cmd.ExecuteScalarAsync();

        Assert.True(Convert.ToInt64(value) == 1, $"secure_delete is {value}; it must be ON on every connection.");
    }

    [Fact]
    public async Task ClearingHistoryLeavesNoTraceOfTheContentInTheDatabaseFile()
    {
        var (folder, factory) = Host();
        using var _ = folder;
        using var __ = factory;
        var client = factory.CreateAuthenticatedClient();
        var (roomId, marker) = await SeedRoomAsync(factory, "erase-clear");

        // Positive control: the marker must be readable on disk before the delete, or the check below proves nothing.
        Assert.Contains(marker, ReadDatabaseText(folder.Path), StringComparison.Ordinal);

        var response = await client.DeleteAsync($"/api/rooms/{roomId}/messages");
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);

        var ftsHits = await CountFtsAsync(factory, marker);
        await factory.DisposeAsync();

        // AC1: neither the live tables, nor the FTS copy, nor a free page, nor the WAL still holds the text.
        Assert.Equal(0, ftsHits);
        Assert.DoesNotContain(marker, ReadDatabaseText(folder.Path), StringComparison.Ordinal);
    }

    [Fact]
    public async Task DeletingARoomLeavesNoTraceOfTheContentInTheDatabaseFile()
    {
        var (folder, factory) = Host();
        using var _ = folder;
        using var __ = factory;
        var client = factory.CreateAuthenticatedClient();
        var (roomId, marker) = await SeedRoomAsync(factory, "erase-delete");

        var response = await client.DeleteAsync($"/api/rooms/{roomId}");
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        await factory.DisposeAsync();

        Assert.DoesNotContain(marker, ReadDatabaseText(folder.Path), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheConfirmationReportsBackupCopiesWithoutTheirPathsOrContent()
    {
        var (folder, factory) = Host();
        using var _ = folder;
        using var __ = factory;
        var client = factory.CreateAuthenticatedClient();
        // Created after the host, so the database file - and therefore the backup folder - already exists.
        var copy = WriteBackupCopy(factory, "before-clear");

        var report = await client.GetFromJsonAsync<JsonElement>("/api/rooms/backups");

        Assert.True(report.GetProperty("count").GetInt32() >= 1);
        Assert.NotEqual(JsonValueKind.Null, report.GetProperty("newestUtc").ValueKind);
        Assert.DoesNotContain(folder.Path, report.GetRawText(), StringComparison.Ordinal);
        Assert.Contains("before-clear", copy, StringComparison.Ordinal);
        // Names are the snapshot the opt-in sends back; without them the confirmation cannot offer anything the
        // server will honour, because a time heuristic would also destroy copies made after the confirmation.
        Assert.Contains(Path.GetFileName(copy), report.GetProperty("names").EnumerateArray().Select(n => n.GetString()));
    }

    [Fact]
    public async Task ClearingHistoryWithoutTheOptionKeepsEveryBackupCopy()
    {
        var (folder, factory) = Host();
        using var _ = folder;
        using var __ = factory;
        var client = factory.CreateAuthenticatedClient();
        var (roomId, _) = await SeedRoomAsync(factory, "erase-optout");
        var copy = WriteBackupCopy(factory, "kept");

        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/rooms/{roomId}/messages")).StatusCode);

        // Deleting content must never destroy a restore point the user did not agree to lose (#598 ruling).
        Assert.True(File.Exists(copy));
    }

    [Fact]
    public async Task ClearingHistoryWithTheOptionRemovesTheListedCopiesAndAuditsIt()
    {
        var (folder, factory) = Host();
        using var _ = folder;
        using var __ = factory;
        var client = factory.CreateAuthenticatedClient();
        var (roomId, _) = await SeedRoomAsync(factory, "erase-optin");
        var listed = WriteBackupCopy(factory, "listed");
        var auditBefore = await CountAuditAsync(factory, "room.backups.deleted");

        var request = new HttpRequestMessage(HttpMethod.Delete, $"/api/rooms/{roomId}/messages")
        {
            Content = JsonContent.Create(new RoomsEndpoints.EraseBackupCopiesRequest([Path.GetFileName(listed)])),
        };
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(request)).StatusCode);

        Assert.False(File.Exists(listed));
        var audit = await SingleAuditAsync(factory, "room.backups.deleted");
        // AC3 of #1071: the outcome vocabulary tells apart all deleted, some kept and none found, so the old
        // "succeeded" - which a locked copy also produced - becomes "all_deleted" here. Nothing else about this
        // opt-in-and-everything-deleted case changes (AC4).
        Assert.Equal("all_deleted", audit.GetProperty("outcome").GetString());
        Assert.Equal(auditBefore + 1, await CountAuditAsync(factory, "room.backups.deleted"));
    }

    [Fact]
    public async Task ACopyWrittenAfterTheConfirmationSurvives()
    {
        var (folder, factory) = Host();
        using var _ = folder;
        using var __ = factory;
        var client = factory.CreateAuthenticatedClient();
        var (roomId, _) = await SeedRoomAsync(factory, "erase-race");
        var listed = WriteBackupCopy(factory, "listed");
        var newer = WriteBackupCopy(factory, "newest");

        var request = new HttpRequestMessage(HttpMethod.Delete, $"/api/rooms/{roomId}")
        {
            Content = JsonContent.Create(new RoomsEndpoints.EraseBackupCopiesRequest([Path.GetFileName(listed)])),
        };
        await client.SendAsync(request);

        // The snapshot is the list the user confirmed, not "everything older than now": a backup taken between the
        // confirmation and the request is the operator's newest restore point and must stay.
        Assert.False(File.Exists(listed));
        Assert.True(File.Exists(newer));
    }

    /// <summary>
    /// Issue #1071 AC1/AC3 (red before the fix): a listed copy that another program holds open is skipped by
    /// <c>DeleteBackupCopies</c>, which returns only the number removed. Today the delete answers 204 with nothing
    /// about it, and the audit says "none_found" as if there had never been a copy. Proposed contract, agreed with
    /// @Developer: a 200 with <c>backupCopiesKept</c> when at least one copy survived, and the outcome vocabulary
    /// "all_deleted" / "some_kept" / "none_found".
    /// </summary>
    [Fact]
    public async Task DeletingARoomReportsACopyThatCouldNotBeDeletedAndAuditsItAsSomeKept()
    {
        var (folder, factory) = Host();
        using var _ = folder;
        using var __ = factory;
        var client = factory.CreateAuthenticatedClient();
        var (roomId, _) = await SeedRoomAsync(factory, "erase-locked");
        var listed = WriteBackupCopy(factory, "locked");
        var unlisted = WriteBackupCopy(factory, "unlisted");

        // The antivirus/sync-client stand-in: an exclusive handle, so File.Delete fails with a sharing violation.
        using (File.Open(listed, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var request = new HttpRequestMessage(HttpMethod.Delete, $"/api/rooms/{roomId}")
            {
                Content = JsonContent.Create(new RoomsEndpoints.EraseBackupCopiesRequest([Path.GetFileName(listed)])),
            };
            var response = await client.SendAsync(request);

            // AC1: the delete itself still succeeds - the user must not be told to retry a completed erasure - and
            // the body says what survived. Red before the fix: the endpoint answers 204 with no body at all.
            Assert.True(
                response.StatusCode is HttpStatusCode.OK or HttpStatusCode.NoContent,
                $"Expected 200 or 204, got {(int)response.StatusCode} {response.StatusCode}.");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var body = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(1, body.GetProperty("backupCopiesKept").GetInt32());
        }

        var audit = await SingleAuditAsync(factory, "room.backups.deleted");
        Assert.Equal("some_kept", audit.GetProperty("outcome").GetString());

        // Only what the user agreed to lose is touched; the untouched copy of course stays.
        Assert.True(File.Exists(unlisted));
    }

    [Fact]
    public async Task DeletingEveryListedCopyStillAnswersNoContentAndAuditsAllDeleted()
    {
        var (folder, factory) = Host();
        using var _ = folder;
        using var __ = factory;
        var client = factory.CreateAuthenticatedClient();
        var (roomId, _) = await SeedRoomAsync(factory, "erase-all-deleted");
        var listed = WriteBackupCopy(factory, "deleted");

        var request = new HttpRequestMessage(HttpMethod.Delete, $"/api/rooms/{roomId}")
        {
            Content = JsonContent.Create(new RoomsEndpoints.EraseBackupCopiesRequest([Path.GetFileName(listed)])),
        };
        var response = await client.SendAsync(request);

        // AC4: the happy path is byte-for-byte unchanged - no body, no warning in the UI.
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.False(File.Exists(listed));
        Assert.Equal("all_deleted", (await SingleAuditAsync(factory, "room.backups.deleted")).GetProperty("outcome").GetString());
    }

    [Fact]
    public async Task AListedCopyThatWasAlreadyGoneAuditsNoneFound()
    {
        var (folder, factory) = Host();
        using var _ = folder;
        using var __ = factory;
        var client = factory.CreateAuthenticatedClient();
        var (roomId, _) = await SeedRoomAsync(factory, "erase-vanished");
        var listed = WriteBackupCopy(factory, "removed-before-request");
        File.Delete(listed);

        var request = new HttpRequestMessage(HttpMethod.Delete, $"/api/rooms/{roomId}/messages")
        {
            Content = JsonContent.Create(new RoomsEndpoints.EraseBackupCopiesRequest([Path.GetFileName(listed)])),
        };
        await client.SendAsync(request);

        // "none_found" must keep meaning "there was nothing to remove", never "every copy was locked".
        Assert.Equal("none_found", (await SingleAuditAsync(factory, "room.backups.deleted")).GetProperty("outcome").GetString());
    }

    [Fact]
    public async Task ClearingHistoryReportsACopyThatCouldNotBeDeletedAndAuditsItAsSomeKept()
    {
        // AC1 names both entry points, and they are two different handlers: the history clear ends in its own
        // Results.NoContent() (RoomMessageEndpoints.cs:110), so it must change too.
        var (folder, factory) = Host();
        using var _ = folder;
        using var __ = factory;
        var client = factory.CreateAuthenticatedClient();
        var (roomId, _) = await SeedRoomAsync(factory, "erase-locked-history");
        var listed = WriteBackupCopy(factory, "locked-history");

        using (File.Open(listed, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var request = new HttpRequestMessage(HttpMethod.Delete, $"/api/rooms/{roomId}/messages")
            {
                Content = JsonContent.Create(new RoomsEndpoints.EraseBackupCopiesRequest([Path.GetFileName(listed)])),
            };
            var response = await client.SendAsync(request);

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var body = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(1, body.GetProperty("backupCopiesKept").GetInt32());
        }

        Assert.Equal("some_kept", (await SingleAuditAsync(factory, "room.backups.deleted")).GetProperty("outcome").GetString());
    }

    [Fact]
    public async Task ANameOutsideTheBackupFolderCannotBeUsedToEraseOtherFiles()
    {
        var (folder, factory) = Host();
        using var _ = folder;
        using var __ = factory;
        var client = factory.CreateAuthenticatedClient();
        var (roomId, _) = await SeedRoomAsync(factory, "erase-traversal");
        var outside = Path.Combine(folder.Path, "important.db");
        File.WriteAllText(outside, "not a backup");

        var request = new HttpRequestMessage(HttpMethod.Delete, $"/api/rooms/{roomId}/messages")
        {
            Content = JsonContent.Create(new RoomsEndpoints.EraseBackupCopiesRequest(
                [Path.GetFileName(outside), @"..\important.db", outside])),
        };
        await client.SendAsync(request);

        Assert.True(File.Exists(outside));
    }

    [Fact]
    public async Task TheDocsSayBackupsKeepDeletedContentUntilTheyAreRemoved()
    {
        // AC2: the caveat has to be readable somewhere, not implied by a checkbox.
        var guide = File.ReadAllText(RepoFile("docs", "admin-guide.md"));

        Assert.Contains("secure_delete", guide, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("backup", guide, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("checkpoint", guide, StringComparison.OrdinalIgnoreCase);
    }

    private static string WriteBackupCopy(WebApplicationFactory<Program> factory, string label)
    {
        var directory = BackupDirectory(factory);
        Directory.CreateDirectory(directory);
        var file = Path.Combine(directory, $"asterly-{label}-{Guid.NewGuid():N}.db");
        File.WriteAllText(file, "copy");
        return file;
    }

    private static string BackupDirectory(WebApplicationFactory<Program> factory)
    {
        using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
        var dataSource = db.Database.GetDbConnection().DataSource;
        return Path.GetFullPath(dataSource) + ".backups";
    }

    /// <summary>
    /// Counts rows the FTS5 index still answers for. The delete trigger (<c>RoomMemoryIndex.cs:54-56</c>) keeps the
    /// index in sync, but a row that survives there is content that survived the clear.
    /// </summary>
    private static async Task<int> CountFtsAsync(WebApplicationFactory<Program> factory, string marker)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
        return await db.Database
            .SqlQueryRaw<int>(
                "SELECT COUNT(*) AS \"Value\" FROM \"RoomMemoryChunksFts\" WHERE \"RoomMemoryChunksFts\" MATCH {0}",
                $"\"{marker}\"")
            .SingleAsync();
    }

    private static async Task<int> CountAuditAsync(WebApplicationFactory<Program> factory, string action)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AsterlyDbContext>()
            .AuditEntries.CountAsync(a => a.Action == action);
    }

    private static async Task<JsonElement> SingleAuditAsync(WebApplicationFactory<Program> factory, string action)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var entry = await scope.ServiceProvider.GetRequiredService<AsterlyDbContext>()
            .AuditEntries.AsNoTracking().SingleAsync(a => a.Action == action);
        return JsonSerializer.SerializeToElement(new { outcome = entry.Outcome, detail = entry.Detail });
    }

    private static string RepoFile(params string[] parts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "docs", "admin-guide.md")))
        {
            dir = dir.Parent;
        }

        return Path.Combine([dir?.FullName ?? throw new FileNotFoundException("docs/admin-guide.md was not found above the test binaries."), .. parts]);
    }

    private sealed class TempFolder : IDisposable
    {
        public TempFolder() => Path = Directory.CreateTempSubdirectory("asterly-erasure-").FullName;

        public string Path { get; }

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            try
            {
                Directory.Delete(Path, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }
}
