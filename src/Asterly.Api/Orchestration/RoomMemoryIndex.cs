using System.ComponentModel;
using System.Text;
using System.Text.RegularExpressions;
using Asterly.Api.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using DataChatMessage = Asterly.Api.Data.ChatMessage;

namespace Asterly.Api.Orchestration;

/// <summary>
/// Cross-session room memory: compacted message slices stored as <see cref="RoomMemoryChunk"/> rows and
/// full-text indexed with SQLite FTS5 (kept in sync by triggers), searchable through the <c>memory_search</c> tool.
/// </summary>
public static partial class RoomMemoryIndex
{
    public const string SearchToolName = "memory_search";
    internal const int MaxChunkChars = 1_500;
    private const int MaxResultsCap = 10;
    private const int MaxQueryTerms = 16;

    [GeneratedRegex(@"[\p{L}\p{N}_]+")]
    private static partial Regex TermRegex();

    /// <summary>
    /// Creates the chunk table (for databases older than the model), the FTS5 index and its sync triggers.
    /// Idempotent; backfills the index only when it is first created.
    /// </summary>
    public static async Task EnsureSchemaAsync(AsterlyDbContext db, CancellationToken ct)
    {
        await db.Database.ExecuteSqlRawAsync(
            """
            CREATE TABLE IF NOT EXISTS "RoomMemoryChunks" (
                "Id" TEXT NOT NULL CONSTRAINT "PK_RoomMemoryChunks" PRIMARY KEY,
                "ChatRoomId" TEXT NOT NULL,
                "Content" TEXT NOT NULL,
                "Tags" TEXT NOT NULL,
                "CreatedAt" INTEGER NOT NULL,
                CONSTRAINT "FK_RoomMemoryChunks_ChatRooms_ChatRoomId" FOREIGN KEY ("ChatRoomId") REFERENCES "ChatRooms" ("Id") ON DELETE CASCADE);
            CREATE INDEX IF NOT EXISTS "IX_RoomMemoryChunks_ChatRoomId_CreatedAt" ON "RoomMemoryChunks" ("ChatRoomId", "CreatedAt");
            """,
            ct);

        var ftsExists = await db.Database
            .SqlQueryRaw<int>("SELECT COUNT(*) AS \"Value\" FROM sqlite_master WHERE type = 'table' AND name = 'RoomMemoryChunksFts'")
            .SingleAsync(ct) > 0;

        await db.Database.ExecuteSqlRawAsync(
            """
            CREATE VIRTUAL TABLE IF NOT EXISTS "RoomMemoryChunksFts" USING fts5("ChunkId" UNINDEXED, "Content", "Tags", tokenize = 'unicode61 remove_diacritics 2');
            CREATE TRIGGER IF NOT EXISTS "TR_RoomMemoryChunks_AfterInsert" AFTER INSERT ON "RoomMemoryChunks" BEGIN
                INSERT INTO "RoomMemoryChunksFts" ("ChunkId", "Content", "Tags") VALUES (new."Id", new."Content", new."Tags");
            END;
            CREATE TRIGGER IF NOT EXISTS "TR_RoomMemoryChunks_AfterDelete" AFTER DELETE ON "RoomMemoryChunks" BEGIN
                DELETE FROM "RoomMemoryChunksFts" WHERE "ChunkId" = old."Id";
            END;
            """,
            ct);

        if (!ftsExists)
        {
            await db.Database.ExecuteSqlRawAsync(
                "INSERT INTO \"RoomMemoryChunksFts\" (\"ChunkId\", \"Content\", \"Tags\") SELECT \"Id\", \"Content\", \"Tags\" FROM \"RoomMemoryChunks\";",
                ct);
        }
    }

    /// <summary>Packs a compacted slice into chunks of at most <see cref="MaxChunkChars"/> characters, oldest first.</summary>
    internal static List<RoomMemoryChunk> BuildChunks(Guid roomId, IReadOnlyList<DataChatMessage> slice)
    {
        var chunks = new List<RoomMemoryChunk>();
        var content = new StringBuilder();
        var senders = new List<string>();
        DateTimeOffset lastAt = default;

        void Flush()
        {
            if (content.Length == 0)
            {
                return;
            }

            chunks.Add(new RoomMemoryChunk
            {
                Id = Guid.NewGuid(),
                ChatRoomId = roomId,
                Content = content.ToString(),
                Tags = string.Join(' ', senders.Distinct(StringComparer.OrdinalIgnoreCase)),
                CreatedAt = lastAt
            });
            content.Clear();
            senders.Clear();
        }

        foreach (var message in slice)
        {
            if (string.IsNullOrWhiteSpace(message.Content))
            {
                continue;
            }

            var prefix = $"[{message.SenderName}]: ";
            var budget = MaxChunkChars - prefix.Length;
            var text = message.Content.Trim();
            var line = prefix + (text.Length > budget ? text[..(budget - 3)] + "..." : text);
            if (content.Length > 0 && content.Length + 1 + line.Length > MaxChunkChars)
            {
                Flush();
            }

            if (content.Length > 0)
            {
                content.Append('\n');
            }

            content.Append(line);
            senders.Add(message.SenderName);
            lastAt = message.CreatedAt;
        }

        Flush();
        return chunks;
    }

    /// <summary>
    /// Best-matching chunks (BM25) for the words in <paramref name="query"/>; any FTS syntax in it is ignored.
    /// <paramref name="roomId"/> null searches every room.
    /// </summary>
    public static async Task<List<RoomMemoryChunk>> SearchAsync(
        AsterlyDbContext db,
        Guid? roomId,
        string query,
        int maxResults,
        CancellationToken ct)
    {
        var terms = TermRegex().Matches(query ?? string.Empty)
            .Select(m => m.Value)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(MaxQueryTerms)
            .ToList();
        if (terms.Count == 0)
        {
            return [];
        }

        var match = string.Join(" OR ", terms.Select(t => $"\"{t}\""));
        var limit = Math.Clamp(maxResults, 1, MaxResultsCap);
        return roomId is { } id
            ? await db.RoomMemoryChunks.FromSqlRaw(
                    """
                    SELECT c.* FROM "RoomMemoryChunks" AS c
                    JOIN "RoomMemoryChunksFts" AS f ON f."ChunkId" = c."Id"
                    WHERE "RoomMemoryChunksFts" MATCH {0} AND c."ChatRoomId" = {1}
                    ORDER BY f.rank LIMIT {2}
                    """,
                    match, id, limit)
                .AsNoTracking()
                .ToListAsync(ct)
            : await db.RoomMemoryChunks.FromSqlRaw(
                    """
                    SELECT c.* FROM "RoomMemoryChunks" AS c
                    JOIN "RoomMemoryChunksFts" AS f ON f."ChunkId" = c."Id"
                    WHERE "RoomMemoryChunksFts" MATCH {0}
                    ORDER BY f.rank LIMIT {1}
                    """,
                    match, limit)
                .AsNoTracking()
                .ToListAsync(ct);
    }

    /// <summary>The read-only <c>memory_search</c> tool for bots in <paramref name="roomId"/>.</summary>
    public static AIFunction CreateSearchTool(IServiceScopeFactory scopeFactory, Guid roomId) =>
        AIFunctionFactory.Create(
            async ([Description("Words to look for in past, compacted room conversations (decisions, PRs, notes).")] string query,
                   [Description("Maximum number of memory chunks to return (default 5, max 10).")] int maxResults = 5,
                   [Description("Search every room instead of only this one (default false).")] bool allRooms = false,
                   CancellationToken cancellationToken = default) =>
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
                var hits = await SearchAsync(db, allRooms ? null : roomId, query, maxResults, cancellationToken);
                if (hits.Count == 0)
                {
                    return "No indexed room memory matches that query.";
                }

                var roomIds = hits.Select(h => h.ChatRoomId).Distinct().ToList();
                var roomNames = await db.ChatRooms.AsNoTracking()
                    .Where(r => roomIds.Contains(r.Id))
                    .ToDictionaryAsync(r => r.Id, r => r.Name, cancellationToken);
                var result = new StringBuilder($"Found {hits.Count} memory chunk(s), best match first:\n");
                foreach (var hit in hits)
                {
                    result.Append("\n[room '")
                        .Append(roomNames.GetValueOrDefault(hit.ChatRoomId, "?"))
                        .Append("', ")
                        .Append(hit.CreatedAt.ToString("yyyy-MM-dd"))
                        .Append("]\n")
                        .AppendLine(hit.Content);
                }

                return result.ToString();
            },
            name: SearchToolName,
            description: "Search this room's long-term memory: older conversation slices that were compacted out of the live context.");
}
