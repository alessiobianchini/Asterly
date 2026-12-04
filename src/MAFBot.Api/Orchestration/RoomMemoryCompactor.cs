using System.Text;
using MAFBot.Api.Data;
using Microsoft.Extensions.AI;
using DataChatMessage = MAFBot.Api.Data.ChatMessage;
using MeaiChatMessage = Microsoft.Extensions.AI.ChatMessage;

namespace MAFBot.Api.Orchestration;

/// <summary>
/// Folds the oldest uncompacted room messages into <see cref="ChatRoom.MemorySummary"/> once the
/// uncompacted backlog exceeds a message-count or character threshold, keeping recent messages verbatim.
/// </summary>
internal static class RoomMemoryCompactor
{
    internal const int MaxUncompactedMessages = 30;
    internal const int MaxUncompactedChars = 24_000;
    internal const int KeepRecentMessages = 12;
    internal const int MaxSliceMessages = 40;
    internal const int MaxSummaryChars = 2_500;
    private const int MaxMessageCharsInPrompt = 2_000;
    internal const string SystemPromptMarker = "You maintain the compact long-term memory";
    private static readonly TimeSpan CompactionTimeout = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Messages newer than the room's compaction watermark, oldest first.
    /// </summary>
    internal static IQueryable<DataChatMessage> QueryUncompacted(MafBotDbContext db, ChatRoom room) =>
        room.CompactedThroughCreatedAt is { } watermark
            ? db.ChatMessages.Where(m => m.ChatRoomId == room.Id && m.CreatedAt > watermark)
            : db.ChatMessages.Where(m => m.ChatRoomId == room.Id);

    /// <summary>
    /// Returns the oldest slice to compact, or an empty list when the backlog is under threshold.
    /// </summary>
    internal static List<DataChatMessage> SelectSliceToCompact(IReadOnlyList<DataChatMessage> uncompacted)
    {
        var overThreshold = uncompacted.Count > MaxUncompactedMessages ||
                            uncompacted.Sum(m => m.Content.Length) > MaxUncompactedChars;
        if (!overThreshold || uncompacted.Count <= KeepRecentMessages)
        {
            return [];
        }

        // Capped so a large legacy backlog is compacted progressively over several runs.
        return uncompacted.Take(Math.Min(uncompacted.Count - KeepRecentMessages, MaxSliceMessages)).ToList();
    }

    /// <summary>
    /// Merges <paramref name="slice"/> into the room memory and advances the watermark.
    /// Returns false (room unchanged) when the LLM fails, times out, or returns nothing.
    /// Only cancellation of <paramref name="runCt"/> propagates.
    /// </summary>
    internal static async Task<bool> TryCompactAsync(
        MafBotDbContext db,
        ChatRoom room,
        IReadOnlyList<DataChatMessage> slice,
        IChatClient client,
        ILogger logger,
        CancellationToken runCt,
        RunTokenMeter? tokenMeter = null,
        LlmCallPolicy? llmPolicy = null,
        string endpointName = "default")
    {
        string summary;
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(runCt);
            timeoutCts.CancelAfter(CompactionTimeout);
            var prompt = BuildPrompt(room.MemorySummary, slice);
            // Retried under the run's policy, all within CompactionTimeout so a slow endpoint never blocks the chat.
            var response = await LlmResilience.GetResponseWithRetryAsync(
                client, prompt, endpointName, llmPolicy ?? LlmCallPolicy.Default, timeoutCts.Token);
            summary = (response.Text ?? string.Empty).Trim();
            if (tokenMeter is not null)
            {
                var providerTokens = RunTokenMeter.ProviderTokens(response.Usage);
                var tokens = tokenMeter.Add(providerTokens, prompt.Sum(m => (long)(m.Text?.Length ?? 0)) + (response.Text?.Length ?? 0));
                logger.LogInformation(
                    "Room memory compaction for room {RoomId} used {Tokens} tokens ({Source}).",
                    room.Id, tokens, providerTokens is null ? "estimated" : "provider");
            }
        }
        catch (Exception ex) when (!runCt.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Room memory compaction failed for room {RoomId}; continuing with recent window.", room.Id);
            return false;
        }

        if (summary.Length == 0)
        {
            logger.LogWarning("Room memory compaction returned an empty summary for room {RoomId}.", room.Id);
            return false;
        }

        room.MemorySummary = summary.Length > MaxSummaryChars ? summary[..MaxSummaryChars] : summary;
        room.CompactedThroughCreatedAt = slice[^1].CreatedAt;
        room.MemoryUpdatedAt = DateTimeOffset.UtcNow;
        // The compacted messages stay searchable via memory_search; saved atomically with the new watermark.
        db.RoomMemoryChunks.AddRange(RoomMemoryIndex.BuildChunks(room.Id, slice));
        await db.SaveChangesAsync(runCt);
        return true;
    }

    private static List<MeaiChatMessage> BuildPrompt(string previousSummary, IReadOnlyList<DataChatMessage> slice)
    {
        var system =
            $"{SystemPromptMarker} of a multi-bot group chat room. Merge the previous memory with the new messages " +
            $"into an updated memory of at most {MaxSummaryChars} characters, using exactly these sections:\n" +
            "## Current goal\n## Decisions\n## Verified files/facts\n## Open tasks/blockers\n" +
            "Keep only goals, decisions, constraints, verified files/symbols and open tasks. Drop chit-chat, repetition " +
            "and unverified claims (e.g. a bot saying it ran tests or changed files without tool output). " +
            "Reply with the updated memory only.";

        var user = new StringBuilder();
        user.AppendLine("Previous memory:");
        user.AppendLine(string.IsNullOrWhiteSpace(previousSummary) ? "(none)" : previousSummary);
        user.AppendLine();
        user.AppendLine("New messages (oldest first):");
        foreach (var msg in slice)
        {
            var content = msg.Content.Length > MaxMessageCharsInPrompt ? msg.Content[..MaxMessageCharsInPrompt] + "..." : msg.Content;
            user.Append('[').Append(msg.SenderName).Append("]: ").AppendLine(content);
        }

        return [new MeaiChatMessage(ChatRole.System, system), new MeaiChatMessage(ChatRole.User, user.ToString())];
    }
}
