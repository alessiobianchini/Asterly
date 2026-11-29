using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using MAFBot.Api.Agents;
using MAFBot.Api.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using DataChatMessage = MAFBot.Api.Data.ChatMessage;
using MeaiChatMessage = Microsoft.Extensions.AI.ChatMessage;

namespace MAFBot.Api.Orchestration;

/// <summary>
/// Executes multi-bot group chat turns with @mention routing, autonomous speaker selection,
/// SQLite persistence, and Human-in-the-Loop (HITL) approval pauses.
/// </summary>
public sealed class GroupChatOrchestrator(
    IServiceScopeFactory scopeFactory,
    SpeakerSelector speakerSelector,
    InMemoryRunRegistry runRegistry) : IGroupChatOrchestrator
{
    public async IAsyncEnumerable<OrchestratorEvent> RunRoomTurnAsync(
        Guid roomId,
        string userMessage,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var channel = Channel.CreateBounded<OrchestratorEvent>(new BoundedChannelOptions(200)
        {
            SingleReader = true,
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.Wait
        });

        var executionTask = ExecuteRunAsync(roomId, userMessage, channel.Writer);
        var consumedToEnd = false;

        try
        {
            await using var enumerator = channel.Reader.ReadAllAsync(ct).GetAsyncEnumerator(ct);
            while (!ct.IsCancellationRequested)
            {
                bool hasNext;
                try
                {
                    hasNext = await enumerator.MoveNextAsync();
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    yield break;
                }

                if (!hasNext)
                {
                    consumedToEnd = true;
                    break;
                }

                yield return enumerator.Current;
            }
        }
        finally
        {
            if (consumedToEnd)
            {
                await executionTask;
            }
            else
            {
                // HTTP client disconnected (e.g. browser refresh) or stopped enumerating early: the run keeps
                // going so pending approvals stay resolvable (CancelRoomRun stops it); drain the bounded channel
                // so the producer never blocks, and observe executionTask.
                _ = DrainDetachedRunAsync(channel.Reader, executionTask);
            }
        }
    }

    private static async Task DrainDetachedRunAsync(ChannelReader<OrchestratorEvent> reader, Task executionTask)
    {
        await foreach (var _ in reader.ReadAllAsync())
        {
        }

        await executionTask;
    }

    private async Task ExecuteRunAsync(
        Guid roomId,
        string userMessage,
        ChannelWriter<OrchestratorEvent> writer)
    {
        CancellationTokenSource? runCts = null;
        var turnsCompleted = 0;

        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<MafBotDbContext>();
            var agentFactory = scope.ServiceProvider.GetRequiredService<IRuntimeAgentFactory>();
            var llmClientFactory = scope.ServiceProvider.GetRequiredService<ILlmClientFactory>();
            var logger = scope.ServiceProvider.GetService<ILogger<GroupChatOrchestrator>>()
                ?? (ILogger)Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;

            runCts = runRegistry.RegisterRun(roomId);
            var runCt = runCts.Token;

            var room = await db.ChatRooms
                .Include(r => r.RoomBots)
                    .ThenInclude(rb => rb.BotDefinition)
                        .ThenInclude(b => b.LlmEndpoint)
                .FirstOrDefaultAsync(r => r.Id == roomId, runCt);

            if (room is null)
            {
                await writer.WriteAsync(
                    new RunErrorEvent(roomId, $"Room '{roomId}' was not found.", DateTimeOffset.UtcNow),
                    runCt);
                return;
            }

            var defaultEndpoint = await db.LlmEndpoints
                .OrderByDescending(e => e.IsDefault)
                .FirstOrDefaultAsync(runCt);

            if (defaultEndpoint is null)
            {
                await writer.WriteAsync(
                    new RunErrorEvent(roomId, "No LLM endpoint is configured.", DateTimeOffset.UtcNow),
                    runCt);
                return;
            }

            var enabledBots = room.RoomBots
                .OrderBy(rb => rb.DisplayOrder)
                .Select(rb => rb.BotDefinition)
                .Where(b => b.IsEnabled)
                .ToList();

            var userMsg = new DataChatMessage
            {
                Id = Guid.NewGuid(),
                ChatRoomId = roomId,
                Role = "user",
                SenderName = "User",
                Content = userMessage,
                CreatedAt = DateTimeOffset.UtcNow
            };

            db.ChatMessages.Add(userMsg);
            await db.SaveChangesAsync(runCt);

            await writer.WriteAsync(new RunStartedEvent(roomId, userMsg.Id, DateTimeOffset.UtcNow), runCt);

            if (enabledBots.Count == 0)
            {
                await writer.WriteAsync(
                    new RunFinishedEvent(roomId, "No enabled bots in room", 0, DateTimeOffset.UtcNow),
                    runCt);
                return;
            }

            var uncompacted = await RoomMemoryCompactor.QueryUncompacted(db, room)
                .OrderBy(m => m.CreatedAt)
                .ToListAsync(runCt);
            var sliceToCompact = RoomMemoryCompactor.SelectSliceToCompact(uncompacted);
            if (sliceToCompact.Count > 0)
            {
                await writer.WriteAsync(
                    new OrchestratorStatusEvent(roomId, "compacting_memory", "Compacting room memory...", DateTimeOffset.UtcNow),
                    runCt);

                if (await RoomMemoryCompactor.TryCompactAsync(
                        db, room, sliceToCompact, llmClientFactory.CreateClient(defaultEndpoint), logger, runCt))
                {
                    uncompacted.RemoveRange(0, sliceToCompact.Count);
                }
            }

            // Only messages not yet folded into room.MemorySummary enter the live context.
            var history = uncompacted.TakeLast(MaxContextMessages).ToList();

            var enabledPlugins = await db.PluginRegistryEntries
                .AsNoTracking()
                .Where(p => p.IsEnabled)
                .ToListAsync(runCt);

            var roomPluginBindings = ParsePluginBindings(room.PluginBindingsJson);
            var isUnlimited = room.MaxConsecutiveTurns == 0;
            const int unlimitedHardCeiling = 50;
            var maxTurns = isUnlimited ? unlimitedHardCeiling : room.MaxConsecutiveTurns;
            var lastMessageText = userMessage;
            Guid? lastSpeakerBotId = null;
            Guid? secondLastSpeakerBotId = null;
            const int pingPongTurnLimit = 6;
            var pingPongStreak = 0;
            var pendingMentionQueue = new List<BotDefinition>();
            var recentTurns = new List<(Guid BotId, string NormalizedContent, int ToolCount)>();

            for (var turn = 0; turn < maxTurns; turn++)
            {
                runCt.ThrowIfCancellationRequested();

                var mentionCandidates = lastSpeakerBotId.HasValue
                    ? enabledBots.Where(b => b.Id != lastSpeakerBotId.Value).ToList()
                    : enabledBots;

                var mentionedBots = speakerSelector.ExtractMentionedBots(lastMessageText, mentionCandidates);
                BotDefinition? nextBot = null;
                if (mentionedBots.Count > 0)
                {
                    nextBot = mentionedBots[0];
                    foreach (var extra in mentionedBots.Skip(1))
                    {
                        if (!pendingMentionQueue.Any(b => b.Id == extra.Id))
                        {
                            pendingMentionQueue.Add(extra);
                        }
                    }
                }
                else
                {
                    var queuedIdx = pendingMentionQueue.FindIndex(b => !lastSpeakerBotId.HasValue || b.Id != lastSpeakerBotId.Value);
                    if (queuedIdx >= 0)
                    {
                        nextBot = pendingMentionQueue[queuedIdx];
                        pendingMentionQueue.RemoveAt(queuedIdx);
                    }
                }

                if (nextBot is null)
                {
                    if (room.IsDirect)
                    {
                        if (turnsCompleted == 0)
                        {
                            nextBot = enabledBots[0];
                        }
                        else
                        {
                            await writer.WriteAsync(
                                new RunFinishedEvent(roomId, "Orchestrator finished", turnsCompleted, DateTimeOffset.UtcNow),
                                runCt);
                            return;
                        }
                    }
                    else
                    {
                        await writer.WriteAsync(
                            new OrchestratorStatusEvent(
                                roomId,
                                "selecting_speaker",
                                "Selecting next speaker...",
                                DateTimeOffset.UtcNow),
                            runCt);

                        nextBot = await speakerSelector.SelectNextBotAsync(enabledBots, history, defaultEndpoint, runCt, room.MemorySummary);
                        if (nextBot is null)
                        {
                            await writer.WriteAsync(
                                new RunFinishedEvent(roomId, "Orchestrator finished", turnsCompleted, DateTimeOffset.UtcNow),
                                runCt);
                            return;
                        }
                    }
                }

                pendingMentionQueue.RemoveAll(b => b.Id == nextBot.Id);

                var botEndpoint = nextBot.LlmEndpoint ?? defaultEndpoint;
                var agent = agentFactory.CreateAgent(nextBot, botEndpoint, enabledPlugins, roomPluginBindings);
                var messageId = Guid.NewGuid();

                await writer.WriteAsync(
                    new BotMessageStartEvent(
                        roomId,
                        messageId,
                        nextBot.Id,
                        nextBot.Name,
                        nextBot.AvatarIcon,
                        nextBot.AvatarColor,
                        DateTimeOffset.UtcNow),
                    runCt);

                var session = await agent.CreateSessionAsync(runCt);
                var turnMessages = BuildMeaiMessages(history, nextBot.Name, room.IsDirect ? [] : enabledBots, room.MemorySummary);
                var contentBuilder = new StringBuilder();
                var turnToolCalls = new List<object>();
                var approvalRejected = false;
                var prefixStripped = false;
                var speakerNames = enabledBots.Select(b => b.Name).Append(nextBot.Name).ToList();

                while (true)
                {
                    var approvalRequests = new List<ToolApprovalRequestContent>();

                    await foreach (var update in agent.RunStreamingAsync(turnMessages, session, cancellationToken: runCt))
                    {
                        if (!string.IsNullOrEmpty(update.Text))
                        {
                            contentBuilder.Append(update.Text);
                            string? textToEmit = null;

                            if (prefixStripped)
                            {
                                textToEmit = update.Text;
                            }
                            else
                            {
                                // Buffer until every leading "[Name]:" / "[ Name ]" tag is stripped and the
                                // remainder can no longer turn into another tag.
                                var remainder = StripLeadingSpeakerPrefixes(contentBuilder.ToString(), speakerNames).TrimStart();
                                if (remainder.Length > 0 && !IsPossibleSpeakerPrefixStart(remainder, speakerNames))
                                {
                                    prefixStripped = true;
                                    textToEmit = remainder;
                                }
                            }

                            if (!string.IsNullOrEmpty(textToEmit))
                            {
                                await writer.WriteAsync(
                                    new BotMessageDeltaEvent(
                                        roomId,
                                        messageId,
                                        nextBot.Id,
                                        textToEmit,
                                        DateTimeOffset.UtcNow),
                                    runCt);
                            }
                        }

                        foreach (var content in update.Contents)
                        {
                            if (content is ToolApprovalRequestContent approvalRequest)
                            {
                                approvalRequests.Add(approvalRequest);
                            }
                            else if (content is FunctionCallContent fnCall)
                            {
                                turnToolCalls.Add(new { id = fnCall.CallId, name = fnCall.Name, status = "done" });
                                await writer.WriteAsync(
                                    new ToolCallStartEvent(
                                        roomId,
                                        messageId,
                                        fnCall.CallId,
                                        fnCall.Name,
                                        DateTimeOffset.UtcNow),
                                    runCt);
                            }
                            else if (content is FunctionResultContent fnResult)
                            {
                                await writer.WriteAsync(
                                    new ToolCallEndEvent(
                                        roomId,
                                        messageId,
                                        fnResult.CallId,
                                        string.Empty,
                                        DateTimeOffset.UtcNow),
                                    runCt);
                            }
                        }
                    }

                    if (approvalRequests.Count == 0)
                    {
                        break;
                    }

                    var responseContents = new List<AIContent>(approvalRequests.Count);
                    foreach (var request in approvalRequests)
                    {
                        var (title, rationale, impact) = ExtractApprovalDetails(request, nextBot.Name);
                        var resolution = await RequestAndWaitForApprovalAsync(
                            db,
                            roomId,
                            nextBot,
                            title,
                            rationale,
                            impact,
                            writer,
                            runCt);

                        if (!resolution.Approved)
                        {
                            approvalRejected = true;
                            break;
                        }

                        responseContents.Add(request.CreateResponse(true, resolution.Comment));
                    }

                    if (approvalRejected)
                    {
                        break;
                    }

                    turnMessages = [new MeaiChatMessage(ChatRole.User, responseContents)];
                }

                if (approvalRejected)
                {
                    await writer.WriteAsync(
                        new BotMessageEndEvent(
                            roomId,
                            messageId,
                            nextBot.Id,
                            nextBot.Name,
                            contentBuilder.ToString(),
                            DateTimeOffset.UtcNow),
                        runCt);

                    await writer.WriteAsync(
                        new RunFinishedEvent(roomId, "Approval rejected", turnsCompleted, DateTimeOffset.UtcNow),
                        runCt);
                    return;
                }

                if (nextBot.ApprovalPolicy == ApprovalPolicy.Always)
                {
                    var draftContent = contentBuilder.ToString();
                    var resolution = await RequestAndWaitForApprovalAsync(
                        db,
                        roomId,
                        nextBot,
                        $"Approve {nextBot.Name} response",
                        string.IsNullOrWhiteSpace(draftContent) ? "Bot generated a response." : draftContent,
                        "Response will be posted to the group chat.",
                        writer,
                        runCt);

                    if (!resolution.Approved)
                    {
                        await writer.WriteAsync(
                            new BotMessageEndEvent(
                                roomId,
                                messageId,
                                nextBot.Id,
                                nextBot.Name,
                                draftContent,
                                DateTimeOffset.UtcNow),
                            runCt);

                        await writer.WriteAsync(
                            new RunFinishedEvent(roomId, "Approval rejected", turnsCompleted, DateTimeOffset.UtcNow),
                            runCt);
                        return;
                    }
                }

                var finalContent = StripLeadingSpeakerPrefixes(contentBuilder.ToString(), speakerNames);
                if (string.IsNullOrWhiteSpace(finalContent) && turnToolCalls.Count == 0)
                {
                    await writer.WriteAsync(
                        new BotMessageEndEvent(
                            roomId,
                            messageId,
                            nextBot.Id,
                            nextBot.Name,
                            string.Empty,
                            DateTimeOffset.UtcNow),
                        runCt);

                    await writer.WriteAsync(
                        new RunFinishedEvent(
                            roomId,
                            "Bot produced an empty response",
                            turnsCompleted,
                            DateTimeOffset.UtcNow),
                        runCt);
                    return;
                }

                var botMsg = new DataChatMessage
                {
                    Id = messageId,
                    ChatRoomId = roomId,
                    Role = "assistant",
                    BotDefinitionId = nextBot.Id,
                    SenderName = nextBot.Name,
                    Content = finalContent,
                    ToolCallsJson = turnToolCalls.Count > 0
                        ? System.Text.Json.JsonSerializer.Serialize(turnToolCalls)
                        : "[]",
                    CreatedAt = DateTimeOffset.UtcNow
                };

                db.ChatMessages.Add(botMsg);
                await db.SaveChangesAsync(runCt);
                history.Add(botMsg);
                lastMessageText = finalContent;

                // Length of the current tool-free A <-> B alternation ending with this turn.
                if (turnToolCalls.Count > 0)
                {
                    pingPongStreak = 0;
                }
                else if (pingPongStreak > 0 && nextBot.Id != lastSpeakerBotId)
                {
                    pingPongStreak = pingPongStreak == 1 || nextBot.Id == secondLastSpeakerBotId ? pingPongStreak + 1 : 2;
                }
                else
                {
                    pingPongStreak = 1;
                }

                secondLastSpeakerBotId = lastSpeakerBotId;
                lastSpeakerBotId = nextBot.Id;

                await writer.WriteAsync(
                    new BotMessageEndEvent(
                        roomId,
                        messageId,
                        nextBot.Id,
                        nextBot.Name,
                        finalContent,
                        DateTimeOffset.UtcNow),
                    runCt);

                turnsCompleted++;

                if (isUnlimited && RecordAndDetectLoop(recentTurns, nextBot.Id, finalContent, turnToolCalls.Count))
                {
                    await writer.WriteAsync(
                        new OrchestratorStatusEvent(
                            roomId,
                            "loop_detected",
                            "Loop supervisor stopped repetitive turns.",
                            DateTimeOffset.UtcNow),
                        runCt);

                    await writer.WriteAsync(
                        new RunFinishedEvent(roomId, "Loop supervisor detected repetitive turns", turnsCompleted, DateTimeOffset.UtcNow),
                        runCt);
                    return;
                }

                if (pingPongStreak >= pingPongTurnLimit)
                {
                    await writer.WriteAsync(
                        new OrchestratorStatusEvent(
                            roomId,
                            "ping_pong_detected",
                            $"Stopped a {pingPongStreak}-turn exchange between two bots without tool calls. Your turn.",
                            DateTimeOffset.UtcNow),
                        runCt);

                    await writer.WriteAsync(
                        new RunFinishedEvent(roomId, "Ping-pong guard stopped bot exchange", turnsCompleted, DateTimeOffset.UtcNow),
                        runCt);
                    return;
                }
            }

            await writer.WriteAsync(
                new RunFinishedEvent(roomId, "Max consecutive turns reached", turnsCompleted, DateTimeOffset.UtcNow),
                runCt);
        }
        catch (OperationCanceledException)
        {
            await writer.WriteAsync(
                new RunFinishedEvent(roomId, "Cancelled", turnsCompleted, DateTimeOffset.UtcNow),
                CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await writer.WriteAsync(
                new RunErrorEvent(roomId, ex.Message, DateTimeOffset.UtcNow),
                CancellationToken.None);
        }
        finally
        {
            if (runCts is not null)
            {
                runRegistry.CompleteRun(roomId, runCts);
            }

            writer.TryComplete();
        }
    }

    private async Task<ApprovalResolution> RequestAndWaitForApprovalAsync(
        MafBotDbContext db,
        Guid roomId,
        BotDefinition bot,
        string title,
        string rationale,
        string impact,
        ChannelWriter<OrchestratorEvent> writer,
        CancellationToken runCt)
    {
        var approval = CreatePendingApproval(roomId, bot, title, rationale, impact);
        db.PendingApprovals.Add(approval);
        await db.SaveChangesAsync(runCt);

        var waiter = runRegistry.RegisterApproval(approval.Id);

        try
        {
            await writer.WriteAsync(
                new ApprovalRequiredEvent(
                    roomId,
                    approval.Id,
                    bot.Id,
                    bot.Name,
                    title,
                    rationale,
                    impact,
                    DateTimeOffset.UtcNow),
                runCt);

            await writer.WriteAsync(
                new OrchestratorStatusEvent(
                    roomId,
                    "waiting_approval",
                    $"Waiting for approval for {bot.Name}...",
                    DateTimeOffset.UtcNow),
                runCt);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(runCt);
            timeoutCts.CancelAfter(TimeSpan.FromMinutes(30));
            return await waiter.Task.WaitAsync(timeoutCts.Token);
        }
        catch
        {
            runRegistry.RemoveApproval(approval.Id);
            approval.Status = "Cancelled";
            approval.ResolvedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(CancellationToken.None);
            throw;
        }
    }

    public async Task<bool> ResolveApprovalAsync(
        Guid approvalId,
        bool approved,
        string? comment,
        CancellationToken ct = default)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MafBotDbContext>();

        var approval = await db.PendingApprovals.FirstOrDefaultAsync(a => a.Id == approvalId, ct);
        if (approval is null ||
            !string.Equals(approval.Status, "Pending", StringComparison.OrdinalIgnoreCase) ||
            !runRegistry.HasPendingApproval(approvalId))
        {
            return false;
        }

        approval.Status = approved ? "Approved" : "Rejected";
        approval.Comment = comment;
        approval.ResolvedAt = DateTimeOffset.UtcNow;

        await db.SaveChangesAsync(ct);

        return runRegistry.TryResolveApproval(approvalId, approved, comment);
    }

    public bool CancelRoomRun(Guid roomId) => runRegistry.CancelRun(roomId);

    private const int MaxContextMessages = 30;

    internal static List<MeaiChatMessage> BuildMeaiMessages(
        IReadOnlyList<DataChatMessage> history,
        string currentBotName,
        IReadOnlyList<BotDefinition> enabledBots,
        string? memorySummary = null)
    {
        var window = history.TakeLast(MaxContextMessages).ToList();
        var result = new List<MeaiChatMessage>(window.Count + 1);

        var peers = enabledBots
            .Where(b => !string.Equals(b.Name, currentBotName, StringComparison.OrdinalIgnoreCase))
            .ToList();

        var systemGuidelines = new StringBuilder();
        systemGuidelines.AppendLine($"Identity rule: respond directly as {currentBotName}. Do NOT prefix your response with '[{currentBotName}]:' or any '[Name]:' tag, and never speak on behalf of another teammate.");
        systemGuidelines.AppendLine("Grounding rule: never invent file paths, source code, repository structures, or test/command results you have not directly observed via tools or user messages. If you lack filesystem/repository tools to inspect a local path, state clearly what you cannot access and ask the user to attach files or enable an MCP/CLI plugin.");
        systemGuidelines.AppendLine("No fake execution / no roleplay: it is strictly forbidden to state that a file was modified, a test was run or passed, or a commit/PR/merge was created unless you actually invoked the corresponding tool in this turn and read its output. If you have no write/shell/git tool for that action, say so clearly in at most 2 lines and stop.");
        systemGuidelines.AppendLine("Scope discipline: stay strictly on the stack actually observed in the repository (local app / Windows desktop). Do not design infrastructure nobody asked for (e.g. Docker, Kubernetes, SOPS) unless it is present in the repository or requested by the user.");
        if (peers.Count > 0)
        {
            systemGuidelines.AppendLine("Turn passing: use @BotName only when you truly need a concrete action from that teammate. If you are done or have nothing to add, end your message without any @mention.");
            systemGuidelines.AppendLine("Teammates in this room (you can tag them with @BotName to delegate a task or ask for their input):");
            foreach (var peer in peers)
            {
                systemGuidelines.AppendLine($"- @{peer.Name}: {peer.RoleDescription}");
            }
        }
        result.Add(new MeaiChatMessage(ChatRole.System, systemGuidelines.ToString().TrimEnd()));

        if (!string.IsNullOrWhiteSpace(memorySummary))
        {
            result.Add(new MeaiChatMessage(ChatRole.System, $"Compacted room memory (earlier verified context):\n{memorySummary}"));
        }

        foreach (var msg in window)
        {
            var isUser = string.Equals(msg.Role, "user", StringComparison.OrdinalIgnoreCase);
            var role = isUser ? ChatRole.User : ChatRole.Assistant;
            var content = !isUser &&
                          !string.Equals(msg.SenderName, currentBotName, StringComparison.OrdinalIgnoreCase) &&
                          !msg.Content.StartsWith($"[{msg.SenderName}]:", StringComparison.Ordinal)
                ? $"[{msg.SenderName}]: {msg.Content}"
                : msg.Content;

            result.Add(new MeaiChatMessage(role, content)
            {
                AuthorName = msg.SenderName
            });
        }

        return result;
    }

    /// <summary>
    /// Removes any leading "[Name]:" / "[ Name ]" speaker tags (colon optional, inner spaces allowed)
    /// for any of <paramref name="botNames"/>, repeatedly.
    /// </summary>
    internal static string StripLeadingSpeakerPrefixes(string content, IEnumerable<string> botNames)
    {
        var names = botNames.Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => Regex.Escape(n.Trim())).ToList();
        if (string.IsNullOrWhiteSpace(content) || names.Count == 0)
        {
            return content;
        }

        var prefixRegex = new Regex(
            $@"^\s*\[\s*(?:{string.Join('|', names)})\s*\]\s*:?\s*",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        var trimmed = content.TrimStart();
        Match match;
        while ((match = prefixRegex.Match(trimmed)).Success)
        {
            trimmed = trimmed[match.Length..];
        }

        return trimmed;
    }

    /// <summary>
    /// True when <paramref name="text"/> is an unterminated "[Na" that may still become a speaker tag.
    /// </summary>
    private static bool IsPossibleSpeakerPrefixStart(string text, IEnumerable<string> botNames)
    {
        if (!text.StartsWith('[') || text.Contains(']'))
        {
            return false;
        }

        var inner = text[1..].Trim();
        return botNames.Any(n => n.StartsWith(inner, StringComparison.OrdinalIgnoreCase));
    }

    internal static bool RecordAndDetectLoop(
        List<(Guid BotId, string NormalizedContent, int ToolCount)> recentTurns,
        Guid botId,
        string content,
        int toolCount)
    {
        const int windowSize = 8;
        var normalized = string.Join(' ',
            content.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            .ToLowerInvariant();

        if (toolCount == 0)
        {
            if (string.IsNullOrEmpty(normalized) &&
                recentTurns.Count > 0 &&
                recentTurns[^1].BotId == botId &&
                recentTurns[^1].ToolCount == 0 &&
                string.IsNullOrEmpty(recentTurns[^1].NormalizedContent))
            {
                return true;
            }

            if (!string.IsNullOrEmpty(normalized))
            {
                var repeatedSameBot = recentTurns.Any(t =>
                    t.BotId == botId &&
                    t.ToolCount == 0 &&
                    string.Equals(t.NormalizedContent, normalized, StringComparison.Ordinal));
                if (repeatedSameBot)
                {
                    return true;
                }
            }
        }

        recentTurns.Add((botId, normalized, toolCount));
        if (recentTurns.Count > windowSize)
        {
            recentTurns.RemoveAt(0);
        }

        // Detect 4-turn A -> B -> A -> B ping-pong without tool calls where at least one bot repeats itself.
        if (recentTurns.Count >= 4)
        {
            var n = recentTurns.Count;
            var a1 = recentTurns[n - 4];
            var b1 = recentTurns[n - 3];
            var a2 = recentTurns[n - 2];
            var b2 = recentTurns[n - 1];
            if (a1.BotId == a2.BotId &&
                b1.BotId == b2.BotId &&
                a1.BotId != b1.BotId &&
                a1.ToolCount == 0 && b1.ToolCount == 0 && a2.ToolCount == 0 && b2.ToolCount == 0 &&
                (string.Equals(a1.NormalizedContent, a2.NormalizedContent, StringComparison.Ordinal) ||
                 string.Equals(b1.NormalizedContent, b2.NormalizedContent, StringComparison.Ordinal)))
            {
                return true;
            }
        }

        return false;
    }

    private static IReadOnlyList<string> ParsePluginBindings(string? pluginBindingsJson)
    {
        if (string.IsNullOrWhiteSpace(pluginBindingsJson))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<string>>(pluginBindingsJson) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static PendingApproval CreatePendingApproval(
        Guid roomId,
        BotDefinition bot,
        string title,
        string rationale,
        string impact) => new()
    {
        Id = Guid.NewGuid(),
        ChatRoomId = roomId,
        BotDefinitionId = bot.Id,
        BotName = bot.Name,
        Title = title,
        Rationale = rationale,
        Impact = impact,
        Status = "Pending",
        CreatedAt = DateTimeOffset.UtcNow
    };

    private static (string Title, string Rationale, string Impact) ExtractApprovalDetails(
        ToolApprovalRequestContent request,
        string botName)
    {
        var fnCall = request.ToolCall as FunctionCallContent;
        var args = fnCall?.Arguments;
        var toolName = fnCall?.Name ?? "tool";
        var title = GetStringArg(args, "title");
        var rationale = GetStringArg(args, "rationale");
        var impact = GetStringArg(args, "impact");

        if (title is null && args is { Count: > 0 })
        {
            title = $"Approve {toolName} ({botName})";
            if (rationale is null)
            {
                var serialized = System.Text.Json.JsonSerializer.Serialize(args);
                rationale = serialized.Length > 500 ? serialized[..500] + "..." : serialized;
            }
            impact ??= $"Executes tool '{toolName}' with the specified parameters.";
        }

        return (
            title ?? $"Approve {botName} action",
            rationale ?? $"Tool '{toolName}' requires human approval.",
            impact ?? "Proceeds with the proposed action.");
    }

    private static string? GetStringArg(IDictionary<string, object?>? args, string key)
    {
        if (args is null || !args.TryGetValue(key, out var value) || value is null)
        {
            return null;
        }

        return value.ToString();
    }
}
