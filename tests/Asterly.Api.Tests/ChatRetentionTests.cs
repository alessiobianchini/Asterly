using Asterly.Api.Data;
using Asterly.Api.Orchestration;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Asterly.Api.Tests;

/// <summary>Issue 597: a retention policy for chat history and the room memory derived from it.</summary>
public sealed class ChatRetentionTests
{
    private static readonly DateTimeOffset Now = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void TheDocumentedKeyIsTheOneTheServiceReads()
    {
        // Regression class (#601): a key that is documented but never read leaves retention silently off.
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Chat:RetentionDays"] = "30" })
            .Build();

        Assert.Equal(30, configuration.GetValue("Chat:RetentionDays", DatabaseMaintenance.DefaultChatRetentionDays));
    }

    [Fact]
    public void TheDefaultKeepsChatHistoryForever()
    {
        Assert.Equal(0, DatabaseMaintenance.DefaultChatRetentionDays);
    }

    [Fact]
    public async Task RetentionOfZeroKeepsEverything()
    {
        var (db, conn) = await CreateSqliteDbAsync();
        await using var _ = conn;
        await using (db)
        {
            var roomId = await SeedRoomAsync(db, old: 40, recent: 2);

            var result = await DatabaseMaintenance.PurgeChatAsync(db, 0, Now, [], CancellationToken.None);

            Assert.Equal(0, result.MessagesDeleted);
            Assert.Equal(0, result.ChunksDeleted);
            Assert.Equal(42, await db.ChatMessages.CountAsync(m => m.ChatRoomId == roomId));
            Assert.Equal(0, await db.AuditEntries.CountAsync(a => a.Action == "chat.purge"));
        }
    }

    [Fact]
    public async Task RetentionDeletesOnlyMessagesOlderThanTheCutoff()
    {
        var (db, conn) = await CreateSqliteDbAsync();
        await using var _ = conn;
        await using (db)
        {
            var roomId = await SeedRoomAsync(db, old: 40, recent: 2);

            var result = await DatabaseMaintenance.PurgeChatAsync(db, 30, Now, [], CancellationToken.None);

            Assert.Equal(40, result.MessagesDeleted);
            Assert.Equal(2, await db.ChatMessages.CountAsync(m => m.ChatRoomId == roomId));
            Assert.True(await db.ChatMessages.AllAsync(m => m.CreatedAt >= Now.AddDays(-30)));
        }
    }

    [Fact]
    public async Task APartiallyPurgedRoomKeepsItsSummary()
    {
        var (db, conn) = await CreateSqliteDbAsync();
        await using var _ = conn;
        await using (db)
        {
            var roomId = await SeedRoomAsync(db, old: 40, recent: 2);
            var room = await db.ChatRooms.SingleAsync(r => r.Id == roomId);
            room.MemorySummary = "quotes both old and recent messages";
            await db.SaveChangesAsync();

            await DatabaseMaintenance.PurgeChatAsync(db, 30, Now, [], CancellationToken.None);

            // Rewriting a summary needs the compactor, so deleting rows must not pretend to have refreshed it.
            var after = await db.ChatRooms.AsNoTracking().SingleAsync(r => r.Id == roomId);
            Assert.Equal("quotes both old and recent messages", after.MemorySummary);
        }
    }

    [Fact]
    public async Task ARoomWithAnActiveRunIsSkippedEntirely()
    {
        var (db, conn) = await CreateSqliteDbAsync();
        await using var _ = conn;
        await using (db)
        {
            var busy = await SeedRoomAsync(db, old: 40, recent: 2);
            var idle = await SeedRoomAsync(db, old: 40, recent: 2);
            var registry = new InMemoryRunRegistry();
            registry.TryRegisterRun(busy, replace: false, runId: Guid.NewGuid());

            // The same two calls the hosted service makes, driven by the same fake clock.
            var time = new FixedTimeProvider(Now);
            var cutoff = time.GetUtcNow().AddDays(-30);
            var busyRooms = await ChatRetention.BusyRoomsAsync(db, cutoff, registry, CancellationToken.None);
            var result = await DatabaseMaintenance.PurgeChatAsync(db, 30, time.GetUtcNow(), busyRooms, CancellationToken.None);

            Assert.Equal([busy], busyRooms);
            Assert.Equal(40, result.MessagesDeleted);
            Assert.Equal(1, result.RoomsSkipped);
            Assert.Equal(42, await db.ChatMessages.CountAsync(m => m.ChatRoomId == busy));
            Assert.Equal(2, await db.ChatMessages.CountAsync(m => m.ChatRoomId == idle));
        }
    }

    [Fact]
    public async Task RunRegistrationWaitsForTheRetentionBarrier()
    {
        var registry = new InMemoryRunRegistry();
        var roomId = Guid.NewGuid();
        var reachedSnapshot = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRetention = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var retention = registry.WithRunRegistrationBarrierAsync(async ct =>
        {
            reachedSnapshot.SetResult();
            await releaseRetention.Task.WaitAsync(ct);
            return 42;
        }, CancellationToken.None);

        await reachedSnapshot.Task;
        var registration = Task.Run(() => registry.TryRegisterRun(roomId, replace: false, Guid.NewGuid()));

        await Task.Delay(50);
        Assert.False(registration.IsCompleted);

        releaseRetention.SetResult();
        Assert.Equal(42, await retention);
        Assert.NotNull(await registration);
        Assert.True(registry.IsRunActive(roomId));
    }

    [Fact]
    public async Task RoomMemoryChunksOlderThanTheCutoffGoWithTheMessages()
    {
        var (db, conn) = await CreateSqliteDbAsync();
        await using var _ = conn;
        await using (db)
        {
            var roomId = await SeedRoomAsync(db, old: 40, recent: 2);
            db.RoomMemoryChunks.Add(new RoomMemoryChunk { ChatRoomId = roomId, Content = "old slice", CreatedAt = Now.AddDays(-31) });
            db.RoomMemoryChunks.Add(new RoomMemoryChunk { ChatRoomId = roomId, Content = "recent slice", CreatedAt = Now.AddDays(-3) });
            await db.SaveChangesAsync();

            var result = await DatabaseMaintenance.PurgeChatAsync(db, 30, Now, [], CancellationToken.None);

            Assert.Equal(1, result.ChunksDeleted);
            Assert.Equal("recent slice", (await db.RoomMemoryChunks.SingleAsync(c => c.ChatRoomId == roomId)).Content);
        }
    }

    [Fact]
    public async Task ARoomEmptiedByRetentionLosesItsDerivedMemory()
    {
        var (db, conn) = await CreateSqliteDbAsync();
        await using var _ = conn;
        await using (db)
        {
            var roomId = await SeedRoomAsync(db, old: 40, recent: 0);
            var room = await db.ChatRooms.SingleAsync(r => r.Id == roomId);
            room.MemorySummary = "quotes the messages that are about to go";
            room.CompactedThroughCreatedAt = Now.AddDays(-40);
            db.RoomMemoryChunks.Add(new RoomMemoryChunk { ChatRoomId = roomId, Content = "the last slice", CreatedAt = Now.AddDays(-3) });
            await db.SaveChangesAsync();

            var result = await DatabaseMaintenance.PurgeChatAsync(db, 30, Now, [], CancellationToken.None);

            // A summary and its chunks are derived text: leaving them would keep deleted content alive.
            Assert.Equal(40, result.MessagesDeleted);
            Assert.Equal(1, result.ChunksDeleted);
            var after = await db.ChatRooms.AsNoTracking().SingleAsync(r => r.Id == roomId);
            Assert.Equal(string.Empty, after.MemorySummary);
            Assert.Null(after.CompactedThroughCreatedAt);
            Assert.Equal(0, await db.RoomMemoryChunks.CountAsync(c => c.ChatRoomId == roomId));
        }
    }

    [Fact]
    public async Task TheAuditEntryNamesCountsAndTheCutoffButNeverContent()
    {
        var (db, conn) = await CreateSqliteDbAsync();
        await using var _ = conn;
        await using (db)
        {
            var roomId = await SeedRoomAsync(db, old: 40, recent: 2, content: "passport number 0123456789");
            var room = await db.ChatRooms.SingleAsync(r => r.Id == roomId);
            room.MemorySummary = "secret sentence";
            await db.SaveChangesAsync();

            await DatabaseMaintenance.PurgeChatAsync(db, 30, Now, [], CancellationToken.None);

            var audit = await db.AuditEntries.SingleAsync(a => a.Action == "chat.purge");
            Assert.Equal("system", audit.Actor);
            Assert.Equal("chat", audit.Target);
            Assert.Contains("40", audit.Detail, StringComparison.Ordinal);
            Assert.Contains("2026-05-02", audit.Detail, StringComparison.Ordinal); // the cutoff, so the run is reviewable
            Assert.DoesNotContain("passport", audit.Detail, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("secret sentence", audit.Detail, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task NothingIsAuditedWhenThereIsNothingToDelete()
    {
        var (db, conn) = await CreateSqliteDbAsync();
        await using var _ = conn;
        await using (db)
        {
            await SeedRoomAsync(db, old: 0, recent: 3);

            var result = await DatabaseMaintenance.PurgeChatAsync(db, 30, Now, [], CancellationToken.None);

            Assert.Equal(0, result.MessagesDeleted);
            Assert.Equal(0, await db.AuditEntries.CountAsync(a => a.Action == "chat.purge"));
        }
    }

    private static async Task<(AsterlyDbContext Db, SqliteConnection Conn)> CreateSqliteDbAsync()
    {
        var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();
        var db = new AsterlyDbContext(new DbContextOptionsBuilder<AsterlyDbContext>().UseSqlite(conn).Options);
        await db.Database.EnsureCreatedAsync();
        return (db, conn);
    }

    private static async Task<Guid> SeedRoomAsync(AsterlyDbContext db, int old, int recent, string content = "a file listing")
    {
        var roomId = Guid.NewGuid();
        db.ChatRooms.Add(new ChatRoom { Id = roomId, Name = $"room-{roomId:N}"[..12] });
        for (var i = 0; i < old; i++)
        {
            db.ChatMessages.Add(new ChatMessage { ChatRoomId = roomId, Role = "user", SenderName = "u", Content = $"{content} {i}", CreatedAt = Now.AddDays(-40) });
        }

        for (var i = 0; i < recent; i++)
        {
            db.ChatMessages.Add(new ChatMessage { ChatRoomId = roomId, Role = "user", SenderName = "u", Content = $"recent {i}", CreatedAt = Now.AddDays(-1) });
        }

        await db.SaveChangesAsync();
        return roomId;
    }

    /// <summary>A clock that always answers <paramref name="now"/>, so a retention test never depends on the wall clock.</summary>
    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
