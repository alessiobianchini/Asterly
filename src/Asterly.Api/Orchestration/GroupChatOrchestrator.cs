using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Asterly.Api.Agents;
using Asterly.Api.Data;
using Asterly.Api.Plugins;
using Asterly.Api.Wiki;
using Microsoft.Agents.AI;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using DataChatMessage = Asterly.Api.Data.ChatMessage;
using MeaiChatMessage = Microsoft.Extensions.AI.ChatMessage;

namespace Asterly.Api.Orchestration;

/// <summary>
/// Executes multi-bot group chat turns with @mention routing, autonomous speaker selection,
/// SQLite persistence, and Human-in-the-Loop (HITL) approval pauses.
/// </summary>
public sealed partial class GroupChatOrchestrator(
    IServiceScopeFactory scopeFactory,
    SpeakerSelector speakerSelector,
    InMemoryRunRegistry runRegistry,
    LlmOutageRegistry? outageRegistry = null) : IGroupChatOrchestrator
    {
    public async IAsyncEnumerable<OrchestratorEvent> RunRoomTurnAsync(
        Guid roomId,
        string userMessage,
        [EnumeratorCancellation] CancellationToken ct = default,
        bool replaceActiveRun = false,
        string senderName = "User")
    {
        var channel = Channel.CreateBounded<OrchestratorEvent>(new BoundedChannelOptions(200)
        {
            SingleReader = true,
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.Wait
        });

        var executionTask = ExecuteRunAsync(roomId, userMessage, replaceActiveRun, senderName, channel.Writer);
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
        bool replaceActiveRun,
        string senderName,
        ChannelWriter<OrchestratorEvent> writer)
    {
        CancellationTokenSource? runCts = null;
        string? speakingBotName = null;
        var turnsCompleted = 0;
        var humanApprovalsRequested = 0;
        string? approvalMode = null;

        // RunId is also the user message id, i.e. the AG-UI runId: logs, events and the UI share one id.
        var runId = Guid.NewGuid();
        var runTaint = RunTaint.BeginRun(); // #109: flows to tool approval checks of every bot in this run
        await using var scope = scopeFactory.CreateAsyncScope();
        var logger = scope.ServiceProvider.GetService<ILogger<GroupChatOrchestrator>>()
            ?? (ILogger)Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
        var metrics = scope.ServiceProvider.GetService<AsterlyMetrics>();
        using var logScope = logger.BeginScope(new Dictionary<string, object> { ["RunId"] = runId, ["RoomId"] = roomId });
        writer = new RunTelemetryWriter(writer, metrics, logger, runId, scope.ServiceProvider.GetService<RunNotificationFeed>(), scope.ServiceProvider.GetService<LiveTurnTracker>());

        try
        {
            var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
            var agentFactory = scope.ServiceProvider.GetRequiredService<IRuntimeAgentFactory>();
            var llmClientFactory = scope.ServiceProvider.GetRequiredService<ILlmClientFactory>();
            var configuration = scope.ServiceProvider.GetService<IConfiguration>();
            var approvalTimeout = ReadApprovalTimeout(configuration);
            var runLimits = RunLimits.Read(configuration);
            var resilience = ResilienceOptions.Read(configuration);
            var maxWatchdogResumes = ReadMaxWatchdogResumes(configuration);
            // #249: the machine-wide AGENTS.md is read from configuration only; the room's own files are discovered
            // from its folders per turn, so editing a file takes effect on the next turn without any migration.
            var agentsMdGlobalPath = AgentsMdSettings.Read(configuration).EffectiveGlobalFilePath;

            runCts = runRegistry.TryRegisterRun(roomId, replaceActiveRun, runId);
            if (runCts is null)
            {
                // Another tab is running this room: refuse instead of silently cancelling its run.
                await writer.WriteAsync(new RoomBusyEvent(roomId, DateTimeOffset.UtcNow), CancellationToken.None);
                return;
            }

            var runCt = runCts.Token;
            var llmPolicy = new LlmCallPolicy(
                resilience,
                metrics,
                logger,
                (detail, ct) => writer.WriteAsync(new OrchestratorStatusEvent(roomId, "retrying", detail, DateTimeOffset.UtcNow), ct));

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

            // #584: the room's own flag is clamped by the policy before anything else reads it, so a room that
            // enabled Turbo Mode before an admin forbade it cannot run in Turbo Mode, instead of only being
            // *reported* as off. Every Turbo decision below uses this local, never room.TurboModeEnabled.
            var turboMode = TurboModePolicy.Effective(room.TurboModeEnabled, configuration);
            approvalMode = turboMode ? "turbo" : "normal";
            TurboSupervisor? turboSupervisor = turboMode
                ? new TurboSupervisor(TurboSupervisorOptions.Read(configuration))
                : null;
            var tier3Options = Tier3SupervisorOptions.Read(configuration);
            var tier3Supervisor = turboMode && tier3Options.Enabled
                ? scope.ServiceProvider.GetService<ITier3Supervisor>()
                : null;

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
                Id = runId,
                ChatRoomId = roomId,
                Role = "user",
                SenderName = senderName,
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
            // Every LLM call of the run (compaction, speaker selection, bot turns) counts toward the token budget.
            var tokenMeter = new RunTokenMeter(metrics);
            if (sliceToCompact.Count > 0)
            {
                await writer.WriteAsync(
                    new OrchestratorStatusEvent(roomId, "compacting_memory", "Compacting room memory...", DateTimeOffset.UtcNow),
                    runCt);

                var compaction = CompactionSettings.Read(configuration);
                var compactionClient = llmClientFactory.CreateClient(defaultEndpoint);
                if (defaultEndpoint.Provider == LlmProviderKind.OpenAiCompatible && compaction.DisablesThinkingFor(defaultEndpoint.Name))
                {
                    compactionClient = new NoThinkingChatClient(compactionClient);
                }

                if (await RoomMemoryCompactor.TryCompactAsync(
                        db, room, sliceToCompact, compactionClient, logger, runCt, tokenMeter, llmPolicy, defaultEndpoint.Name, compaction.Timeout))
                {
                    uncompacted.RemoveRange(0, sliceToCompact.Count);
                }
            }

            // Only messages not yet folded into room.MemorySummary enter the live context.
            var history = uncompacted.TakeLast(MaxContextMessages).ToList();
            var wikiService = scope.ServiceProvider.GetService<IWikiService>();
            var wikiContext = wikiService is null
                ? null
                : await wikiService.GetChatContextAsync(userMessage, runCt);

            var enabledPlugins = await db.PluginRegistryEntries
                .AsNoTracking()
                .Where(p => p.IsEnabled)
                .ToListAsync(runCt);

            var roomPluginBindings = ParsePluginBindings(room.PluginBindingsJson);
            // 0 never means unlimited: it means "use the global cap" (loop supervision stays on for those rooms).
            var isUnlimited = room.MaxConsecutiveTurns == 0;
            var maxTurns = runLimits.EffectiveTurns(room.MaxConsecutiveTurns);
            // Budget: room value if set, else the endpoint of the bot that speaks, else the global cap (0 = unlimited).
            // A room value caps the whole run; otherwise each endpoint is metered on its own tokens.
            var maxTokens = 0L;
            var isTokenUnlimited = true;
            string? budgetEndpoint = null;
            void ResolveBudget(LlmEndpoint endpoint)
            {
                maxTokens = runLimits.ResolveTokenBudget(room.MaxTokensPerRun, endpoint.MaxTokensPerRun);
                isTokenUnlimited = maxTokens <= 0;
                budgetEndpoint = room.MaxTokensPerRun is null ? endpoint.Name : null;
            }
            long BudgetUsed() => budgetEndpoint is null ? tokenMeter.Total : tokenMeter.TotalFor(budgetEndpoint);
            string TokenLimitReason() =>
                $"Token limit reached{(budgetEndpoint is null ? string.Empty : $" on endpoint '{budgetEndpoint}'")} " +
                $"({BudgetUsed()}/{maxTokens}{(tokenMeter.Estimated ? ", estimated" : string.Empty)})";
            ResolveBudget(defaultEndpoint);

            async Task FinishOnLimitAsync(string limitKind, string reason, long used, long limit)
            {
                db.AuditEntries.Add(AuditLog.Create(
                    "run.limit_reached",
                    roomId,
                    null,
                    limitKind,
                    reason,
                    JsonSerializer.Serialize(new { used, limit, estimated = limitKind == "tokens" && tokenMeter.Estimated }),
                    AuditLog.SystemActor,
                    runId: runId));
                await db.SaveChangesAsync(runCt);
                logger.LogWarning("Run in room {RoomId} stopped: {Reason}", roomId, reason);
                await writer.WriteAsync(
                    new RunFinishedEvent(roomId, reason, turnsCompleted, DateTimeOffset.UtcNow, LimitReached: true),
                    runCt);
            }
            var lastMessageText = userMessage;
            Guid? lastSpeakerBotId = null;
            Guid? secondLastSpeakerBotId = null;
            const int pingPongTurnLimit = 6;
            var pingPongStreak = 0;
            var pendingMentionQueue = new List<BotDefinition>();
            var recentTurns = new List<(Guid BotId, string NormalizedContent, int ToolCount)>();
            // Watchdog: bounded auto-resume of non-fatal stalls (issue #96). Every resume is audited.
            var watchdogResumes = 0;
            BotDefinition? watchdogBot = null;
            string? watchdogNudge = null;
            string? unfinishedTurnKind = null;

            // Re-runs the same bot on the next turn when budget and the turn limit allow; false means let the run end.
            async Task<bool> TryWatchdogResumeAsync(BotDefinition bot, string kind, string detail, string? nudge, int turn)
            {
                if (watchdogResumes >= maxWatchdogResumes || turn + 1 >= maxTurns || runCt.IsCancellationRequested)
                {
                    return false;
                }

                watchdogResumes++;
                watchdogBot = bot;
                watchdogNudge = nudge;
                db.AuditEntries.Add(AuditLog.Create(
                    "orchestrator.watchdog.resume",
                    roomId,
                    bot.Name,
                    kind,
                    $"resume {watchdogResumes}/{maxWatchdogResumes}",
                    detail,
                    AuditLog.SystemActor,
                    runId: runId));
                await db.SaveChangesAsync(runCt);
                logger.LogInformation("Watchdog resumed {BotName} in room {RoomId} ({Kind}, {Resume}/{Max})", bot.Name, roomId, kind, watchdogResumes, maxWatchdogResumes);
                await writer.WriteAsync(
                    new OrchestratorStatusEvent(roomId, "watchdog_resume", $"Watchdog: resuming {bot.Name} ({detail})", DateTimeOffset.UtcNow),
                    runCt);
                return true;
            }

            // The run is about to end on its own: resume the last speaker if its turn looked unfinished.
            async Task<bool> TryResumeUnfinishedAsync(int turn)
            {
                var lastBot = enabledBots.FirstOrDefault(b => b.Id == lastSpeakerBotId);
                return unfinishedTurnKind is { } kind && lastBot is not null && await TryWatchdogResumeAsync(
                    lastBot,
                    kind,
                    kind == "tools_without_text" ? "tools executed, no text response" : "work still in progress",
                    kind == "tools_without_text"
                        ? "Watchdog: your previous turn executed tools but returned no text. Continue the task and report the results you observed."
                        : "Watchdog: your previous message said the work is still in progress. Continue with the next step, or state clearly that the task is complete or what blocks it.",
                    turn);
            }

            // Messages the user sent while this run was active join the context at a turn boundary (issue 375).
            // closeIfEmpty is for the points where the run is about to end: an empty drain then closes the run to new
            // messages atomically (issue 377), so none is accepted that this run would never read.
            bool TakeQueuedUserMessages(bool closeIfEmpty = false)
            {
                var queued = runRegistry.DrainQueuedUserMessages(roomId, closeIfEmpty);
                foreach (var message in queued)
                {
                    history.Add(message);
                    lastMessageText = message.Content;
                    // A new instruction replaces a pending watchdog nudge.
                    watchdogBot = null;
                }

                return queued.Count > 0;
            }

            for (var turn = 0; ; turn++)
            {
                runCt.ThrowIfCancellationRequested();
                var tookQueued = false;
                if (turn >= maxTurns)
                {
                    // The cap bounds the turns one user message may cause. A message accepted with 202 while the run
                    // was active is a new user message: it gets its own budget instead of being left unanswered.
                    if (!TakeQueuedUserMessages(closeIfEmpty: true))
                    {
                        break;
                    }

                    maxTurns = turn + runLimits.EffectiveTurns(room.MaxConsecutiveTurns);
                    tookQueued = true;
                }

                tookQueued |= TakeQueuedUserMessages();

                // A queued message may address the bot that just spoke ("@ThatBot do X too"): the last-speaker
                // exclusion only exists to stop bots answering themselves, not to ignore the user.
                var mentionCandidates = lastSpeakerBotId.HasValue && !tookQueued
                    ? enabledBots.Where(b => b.Id != lastSpeakerBotId.Value).ToList()
                    : enabledBots;

                // A watchdog resume takes this turn; @mentions in the stalled message stay unread until it ends.
                var nextBot = watchdogBot;
                watchdogBot = null;
                var mentionedBots = nextBot is null
                    ? speakerSelector.ExtractMentionedBots(lastMessageText, mentionCandidates)
                    : [];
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
                else if (nextBot is null)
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
                        if (turnsCompleted == 0 || tookQueued)
                        {
                            nextBot = enabledBots[0];
                        }
                        else if (await TryResumeUnfinishedAsync(turn))
                        {
                            nextBot = watchdogBot!;
                            watchdogBot = null;
                        }
                        else if (TakeQueuedUserMessages(closeIfEmpty: true))
                        {
                            continue;
                        }
                        else
                        {
                            await writer.WriteAsync(
                                new RunFinishedEvent(roomId, "Orchestrator finished", turnsCompleted, DateTimeOffset.UtcNow),
                                runCt);
                            return;
                        }
                    }
                    else if (room.MentionOnly)
                    {
                        if (TakeQueuedUserMessages(closeIfEmpty: true))
                        {
                            continue;
                        }

                        // Mention-only rooms never pick a speaker autonomously.
                        await writer.WriteAsync(
                            new RunFinishedEvent(roomId, "Mention-only room: no @mention, run finished", turnsCompleted, DateTimeOffset.UtcNow),
                            runCt);
                        return;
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

                        nextBot = await speakerSelector.SelectNextBotAsync(enabledBots, history, defaultEndpoint, runCt, room.MemorySummary, tokenMeter, llmPolicy);
                        if (nextBot is null && await TryResumeUnfinishedAsync(turn))
                        {
                            nextBot = watchdogBot!;
                            watchdogBot = null;
                        }

                        if (nextBot is null)
                        {
                            if (TakeQueuedUserMessages(closeIfEmpty: true))
                            {
                                continue;
                            }

                            await writer.WriteAsync(
                                new RunFinishedEvent(roomId, "Orchestrator finished", turnsCompleted, DateTimeOffset.UtcNow),
                                runCt);
                            return;
                        }
                    }
                }

                pendingMentionQueue.RemoveAll(b => b.Id == nextBot.Id);
                speakingBotName = nextBot.Name;

                var botEndpoint = nextBot.LlmEndpoint ?? defaultEndpoint;
                ResolveBudget(botEndpoint);
                IReadOnlyList<string> roomAllowedFolders = string.IsNullOrWhiteSpace(room.AllowedFoldersJson)
                    ? []
                    : JsonSerializer.Deserialize<List<string>>(room.AllowedFoldersJson) ?? [];
                var roomBotModelIdOverride = room.RoomBots.FirstOrDefault(rb => rb.BotDefinitionId == nextBot.Id)?.ModelIdOverride;
                await agentFactory.PrepareAsync(nextBot, enabledPlugins, roomPluginBindings, turboMode, runCt);
                var runtimeAgent = agentFactory.CreateRuntimeAgent(
                    nextBot,
                    botEndpoint,
                    enabledPlugins,
                    roomPluginBindings,
                    turboMode: turboMode,
                    allowedFolders: roomAllowedFolders,
                    roomId: roomId,
                    roomBotModelIdOverride: roomBotModelIdOverride,
                    roomModelIdOverride: room.ModelIdOverride,
                    tokenMeter: tokenMeter);
                var agent = runtimeAgent.Agent;
                var modelName = ResolveModelName(RuntimeAgentFactory.ResolveModelId(
                    roomBotModelIdOverride, room.ModelIdOverride, nextBot.ModelIdOverride, botEndpoint.ModelId));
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
                var turnMessages = BuildMeaiMessages(
                    history,
                    nextBot.Name,
                    room.IsDirect ? [] : enabledBots,
                    room.MemorySummary,
                    room.Rules,
                    wikiContext: wikiContext,
                    roomProjectContext: room.ProjectContext,
                    roomAllowedFolders: roomAllowedFolders,
                    agentsMdContext: AgentsMdContext.Compose(roomAllowedFolders, agentsMdGlobalPath),
                    turboMode: turboMode);
                if (watchdogNudge is not null)
                {
                    turnMessages.Add(new MeaiChatMessage(ChatRole.User, watchdogNudge));
                    watchdogNudge = null;
                }

                unfinishedTurnKind = null;
                var contentBuilder = new StringBuilder();
                var turnToolCalls = new List<TurnToolCall>();
                var approvalRejected = false;
                var approvalExpired = false;
                var deniedCallIds = new HashSet<string>();
                var toolCallArgs = new Dictionary<string, IDictionary<string, object?>?>();
                var toolCallStarts = new Dictionary<string, long>();
                var prefixStripped = false;
                var speakerNames = enabledBots.Select(b => b.Name).Append(nextBot.Name).ToList();
                long? turnUsageTokens = null;
                long turnInputChars = nextBot.SystemPrompt?.Length ?? 0;
                var firstRound = true;
                var tokenLimitHitMidStream = false;

                try
                {
                while (true)
                {
                    var approvalRequests = new List<ToolApprovalRequestContent>();
                    turnInputChars += turnMessages.Sum(m => (long)(m.Text?.Length ?? 0));

                    // Only the first round of a turn may be retried: after an approval round, tools have been decided.
                    var stream = StreamWithRetryAsync(
                        async (attempt, attemptCt) =>
                        {
                            if (attempt > 1)
                            {
                                session = await agent.CreateSessionAsync(attemptCt);
                            }

                            return agent.RunStreamingAsync(turnMessages, session, cancellationToken: attemptCt);
                        },
                        allowRetry: firstRound,
                        botEndpoint.Name,
                        llmPolicy,
                        runCt);
                    firstRound = false;

                    await foreach (var update in stream)
                    {
                        foreach (var usage in update.Contents.OfType<UsageContent>())
                        {
                            var details = usage.Details;
                            turnUsageTokens = (turnUsageTokens ?? 0) +
                                (details.TotalTokenCount ?? (details.InputTokenCount ?? 0) + (details.OutputTokenCount ?? 0));

                            // Enforce token budget mid-stream: stop streaming as soon as usage reaches the run limit.
                            if (!isTokenUnlimited && BudgetUsed() + turnUsageTokens.Value >= maxTokens)
                            {
                                tokenLimitHitMidStream = true;
                                break;
                            }
                        }

                        if (tokenLimitHitMidStream)
                        {
                            break;
                        }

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
                            if (content is TextReasoningContent reasoning && !string.IsNullOrEmpty(reasoning.Text))
                            {
                                await writer.WriteAsync(
                                    new BotReasoningDeltaEvent(
                                        roomId,
                                        messageId,
                                        nextBot.Id,
                                        reasoning.Text,
                                        DateTimeOffset.UtcNow),
                                    runCt);
                                continue;
                            }
                            if (content is ToolApprovalRequestContent approvalRequest)
                            {
                                approvalRequests.Add(approvalRequest);
                            }
                            else if (content is FunctionCallContent fnCall)
                            {
                                runTaint.Mark(fnCall.Name);
                                turnToolCalls.Add(new TurnToolCall(fnCall.CallId, fnCall.Name, "pending", null));
                                toolCallArgs[fnCall.CallId] = fnCall.Arguments;
                                toolCallStarts[fnCall.CallId] = Stopwatch.GetTimestamp();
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
                                var denied = deniedCallIds.Contains(fnResult.CallId);
                                var refusal = ToolRefusalResult.FromFunctionResult(fnResult.Result);
                                var failed = denied || fnResult.Exception is not null;
                                var status = denied ? "failed" : refusal is not null ? "refused" : failed ? "failed" : "done";
                                var error = denied
                                    ? "Not executed: approval expired."
                                    : refusal is not null
                                        ? SecretRedactor.Redact(refusal.Message)
                                        : fnResult.Exception is { } toolEx ? SecretRedactor.Redact(toolEx.Message) : null;
                                var callIdx = turnToolCalls.FindIndex(c => c.Id == fnResult.CallId);
                                if (callIdx >= 0)
                                {
                                    turnToolCalls[callIdx] = turnToolCalls[callIdx] with { Status = status, Error = error };
                                }

                                toolCallArgs.TryGetValue(fnResult.CallId, out var callArgs);
                                long? durationMs = toolCallStarts.TryGetValue(fnResult.CallId, out var startedAt)
                                    ? (long)Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds
                                    : null;
                                var sentArgs = ToolCallArguments.Format(callArgs);
                                var toolName = callIdx >= 0 ? turnToolCalls[callIdx].Name : "unknown";
                                runtimeAgent.PluginByToolName.TryGetValue(toolName, out var pluginName);
                                // #808: the id is what usage is grouped by, so a renamed plugin keeps one history.
                                Guid? pluginId = runtimeAgent.PluginIdsByToolName is { } pluginIds &&
                                                 pluginIds.TryGetValue(toolName, out var toolPluginId)
                                    ? toolPluginId
                                    : null;
                                db.AuditEntries.Add(AuditLog.Create(
                                    "tool.call",
                                    roomId,
                                    nextBot.Name,
                                    toolName,
                                    error is null ? status : $"{status}: {error}",
                                    AuditLog.ToolCallDetail(pluginName, callArgs, pluginId),
                                    runId: runId));
                                await db.SaveChangesAsync(runCt);

                                await writer.WriteAsync(
                                    new ToolCallEndEvent(
                                        roomId,
                                        messageId,
                                        fnResult.CallId,
                                        callIdx >= 0 ? turnToolCalls[callIdx].Name : string.Empty,
                                        DateTimeOffset.UtcNow,
                                        status,
                                        error,
                                        sentArgs.Json,
                                        sentArgs.Truncated,
                                        durationMs),
                                    runCt);
                            }
                        }
                    }

                    if (tokenLimitHitMidStream || approvalRequests.Count == 0)
                    {
                        break;
                    }

                    var responseContents = new List<AIContent>(approvalRequests.Count);
                    void TrackDenied(ToolApprovalRequestContent request)
                    {
                        if (request.ToolCall is FunctionCallContent call)
                        {
                            deniedCallIds.Add(call.CallId);
                        }
                    }

                    foreach (var request in approvalRequests)
                    {
                        if (approvalExpired)
                        {
                            // Nobody is answering: deny the rest of the batch without opening new approvals.
                            TrackDenied(request);
                            responseContents.Add(request.CreateResponse(false, "Approval expired: not executed."));
                            continue;
                        }

                        var (title, rationale, impact) = ExtractApprovalDetails(request, nextBot.Name);
                        string? supervisorReason = null;
                        if (request.ToolCall is FunctionCallContent outboundCall &&
                            RunTaint.IsOutbound(outboundCall.Name) && runTaint.IsTainted)
                        {
                            db.AuditEntries.Add(AuditLog.Create(
                                "approval.taint",
                                roomId,
                                nextBot.Name,
                                outboundCall.Name,
                                "escalate",
                                $"Private data was read earlier in this run (first: {runTaint.Source}).\n{AuditLog.RedactArguments(outboundCall.Arguments)}",
                                AuditLog.SystemActor,
                                runId: runId));
                            await db.SaveChangesAsync(runCt);
                            rationale = $"This run already read private data (first via {runTaint.Source}); " +
                                $"approve only if this outbound request cannot leak it.\n\n{rationale}";
                        }
                        if (turboMode && turboSupervisor is not null)
                        {
                            var functionCall = request.ToolCall as FunctionCallContent;
                            var decision = turboSupervisor.Evaluate(
                                functionCall?.Name ?? "unknown",
                                functionCall?.Arguments,
                                allowedFolders: roomAllowedFolders);
                            var toolName = functionCall?.Name ?? "unknown";
                            db.AuditEntries.Add(AuditLog.Create(
                                "turbo.supervisor",
                                roomId,
                                nextBot.Name,
                                toolName,
                                decision.AutoApprove ? "allow" : "escalate",
                                $"{decision.Reason}\n{AuditLog.RedactArguments(functionCall?.Arguments)}",
                                AuditLog.SystemActor,
                                runId: runId));
                            await db.SaveChangesAsync(runCt);

                            if (decision.AutoApprove)
                            {
                                responseContents.Add(request.CreateResponse(true, decision.Reason));
                                continue;
                            }

                            supervisorReason = decision.Reason;
                            if (decision.AgentReviewable && tier3Supervisor is not null)
                            {
                                var verdict = await ReviewTier3Async(
                                    tier3Supervisor,
                                    new Tier3Review(nextBot.Name, toolName, AuditLog.RedactArguments(functionCall?.Arguments), decision.Reason),
                                    defaultEndpoint,
                                    tokenMeter,
                                    tier3Options.Timeout,
                                    runCt);
                                db.AuditEntries.Add(AuditLog.Create(
                                    "turbo.supervisor.agent",
                                    roomId,
                                    nextBot.Name,
                                    toolName,
                                    verdict.Outcome,
                                    $"{verdict.Reason}\n{AuditLog.RedactArguments(functionCall?.Arguments)}",
                                    AuditLog.SystemActor,
                                    runId: runId));
                                await db.SaveChangesAsync(runCt);

                                if (verdict.Outcome == "allow")
                                {
                                    responseContents.Add(request.CreateResponse(true, $"Tier 3 supervisor: {verdict.Reason}"));
                                    continue;
                                }

                                supervisorReason = $"{decision.Reason} Tier 3 supervisor: {verdict.Reason}";
                                rationale = $"Tier 3 Supervisor ({verdict.Outcome}): {verdict.Reason}\n\n{rationale}";
                            }

                            rationale = $"Turbo Mode Supervisor: {decision.Reason}\n\n{rationale}";
                        }

                        humanApprovalsRequested++;
                        var resolution = await RequestAndWaitForApprovalAsync(
                            db,
                            roomId,
                            nextBot,
                            title,
                            rationale,
                            impact,
                            writer,
                            approvalTimeout,
                            runId,
                            runCt,
                            supervisorReason);

                        if (resolution.Expired)
                        {
                            // Let the bot see the denial and finish its turn; the run ends after this turn.
                            approvalExpired = true;
                            TrackDenied(request);
                            responseContents.Add(request.CreateResponse(false, $"Approval expired: {resolution.Comment} Not executed."));
                            continue;
                        }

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
                }
                catch (LlmCallException ex) when (
                    contentBuilder.Length == 0 && turnToolCalls.Count == 0 && IsTransientLlmFailure(ex) && !IsConnectionFailure(ex) &&
                    watchdogResumes < maxWatchdogResumes && turn + 1 < maxTurns)
                {
                    // Nothing was shown or executed yet: close the empty bubble and run the same bot again.
                    if (!await TryWatchdogResumeAsync(nextBot, "transient_error", ex.Message, nudge: null, turn))
                    {
                        throw;
                    }

                    await writer.WriteAsync(
                        new BotMessageEndEvent(roomId, messageId, nextBot.Id, nextBot.Name, string.Empty, modelName, 0, DateTimeOffset.UtcNow),
                        runCt);
                    continue;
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
                            modelName,
                            0,
                            DateTimeOffset.UtcNow),
                        runCt);

                    await writer.WriteAsync(
                        new RunFinishedEvent(roomId, "Approval rejected", turnsCompleted, DateTimeOffset.UtcNow),
                        runCt);
                    return;
                }

                // #829 AC2: the floor decides whether a reply needs a human, not only what a tool call needs.
                // nextBot is the EF-tracked row, so the clamp is read-only here as everywhere else.
                if (ApprovalPolicyFloor.Effective(nextBot.ApprovalPolicy, configuration) == ApprovalPolicy.Always)
                {
                    var draftContent = contentBuilder.ToString();
                    humanApprovalsRequested++;
                    var resolution = await RequestAndWaitForApprovalAsync(
                        db,
                        roomId,
                        nextBot,
                        $"Approve {nextBot.Name} response",
                        string.IsNullOrWhiteSpace(draftContent) ? "Bot generated a response." : draftContent,
                        "Response will be posted to the group chat.",
                        writer,
                        approvalTimeout,
                        runId,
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
                                modelName,
                                0,
                                DateTimeOffset.UtcNow),
                            runCt);

                        await writer.WriteAsync(
                            new RunFinishedEvent(
                                roomId,
                                resolution.Expired ? "Approval expired" : "Approval rejected",
                                turnsCompleted,
                                DateTimeOffset.UtcNow),
                            runCt);
                        return;
                    }
                }

                var finalContent = StripLeadingSpeakerPrefixes(ReasoningSanitizer.Strip(contentBuilder.ToString()), speakerNames).Trim();
                if (string.IsNullOrWhiteSpace(finalContent) && turnToolCalls.Count > 0)
                {
                    // Never persist whitespace-only messages: give tool-only turns a visible placeholder.
                    finalContent = ToolsOnlyPlaceholder;
                }

                if (string.IsNullOrWhiteSpace(finalContent) && turnToolCalls.Count == 0)
                {
                    await writer.WriteAsync(
                        new BotMessageEndEvent(
                            roomId,
                            messageId,
                            nextBot.Id,
                            nextBot.Name,
                            string.Empty,
                            modelName,
                            0,
                            DateTimeOffset.UtcNow),
                        runCt);

                    if (tokenLimitHitMidStream)
                    {
                        tokenMeter.Add(turnUsageTokens, turnInputChars + contentBuilder.Length, botEndpoint.Name);
                        await FinishOnLimitAsync(
                            "tokens",
                            TokenLimitReason(),
                            BudgetUsed(),
                            maxTokens);
                        return;
                    }

                    if (!approvalExpired && await TryWatchdogResumeAsync(
                            nextBot,
                            "empty_response",
                            "bot produced an empty response",
                            "Watchdog: your previous reply was empty. Continue the task and report what you did or what blocks you.",
                            turn))
                    {
                        continue;
                    }

                    await writer.WriteAsync(
                        new RunFinishedEvent(
                            roomId,
                            approvalExpired ? "Approval expired" : "Bot produced an empty response",
                            turnsCompleted,
                            DateTimeOffset.UtcNow),
                        runCt);
                    return;
                }

                var unverifiedNotice = UnverifiedToolClaimNotice(finalContent, turnToolCalls);
                if (unverifiedNotice is not null)
                {
                    finalContent = $"{finalContent}\n\n{unverifiedNotice}";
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
                unfinishedTurnKind = UnfinishedTurnKind(finalContent, turnToolCalls.Count);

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

                var tokenCount = tokenMeter.Add(turnUsageTokens, turnInputChars + contentBuilder.Length, botEndpoint.Name);
                await writer.WriteAsync(
                    new BotMessageEndEvent(
                        roomId,
                        messageId,
                        nextBot.Id,
                        nextBot.Name,
                        finalContent,
                        modelName,
                        tokenCount,
                        DateTimeOffset.UtcNow),
                    runCt);

                turnsCompleted++;

                if (approvalExpired)
                {
                    await writer.WriteAsync(
                        new RunFinishedEvent(roomId, "Approval expired", turnsCompleted, DateTimeOffset.UtcNow),
                        runCt);
                    return;
                }

                // Provider usage when reported, otherwise ~4 chars per token over prompt + reply (counted once, above).
                logger.LogInformation(
                    "Turn by {BotName} in room {RoomId} used {TurnTokens} tokens ({TokenSource}); run total {RunTokens}/{MaxTokens} ({RunTokenSource})",
                    nextBot.Name, roomId, tokenCount, turnUsageTokens is null ? "estimated" : "provider",
                    tokenMeter.Total, maxTokens, tokenMeter.Estimated ? "estimated" : "provider");

                if (!isTokenUnlimited && BudgetUsed() >= maxTokens)
                {
                    await FinishOnLimitAsync(
                        "tokens",
                        TokenLimitReason(),
                        BudgetUsed(),
                        maxTokens);
                    return;
                }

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

            await FinishOnLimitAsync("turns", $"Turn limit reached ({turnsCompleted}/{maxTurns})", turnsCompleted, maxTurns);
        }
        catch (OperationCanceledException)
        {
            await writer.WriteAsync(
                new RunFinishedEvent(roomId, "Cancelled", turnsCompleted, DateTimeOffset.UtcNow),
                CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var message = SecretRedactor.Redact(ex.Message);
            if (outageRegistry is { Enabled: true } && ex is LlmCallException llmFailure && IsTransientLlmFailure(llmFailure))
            {
                // The endpoint stayed down after every retry: the recovery service resumes this room when it answers again.
                outageRegistry.RecordFailure(roomId, speakingBotName);
                message += " Asterly will resume this room automatically when the endpoint is back.";
            }

            await PersistRunErrorAsync(roomId, message, logger);
            await writer.WriteAsync(
                new RunErrorEvent(roomId, message, DateTimeOffset.UtcNow),
                CancellationToken.None);
        }
        finally
        {
            if (approvalMode is not null)
            {
                metrics?.ApprovalRequestsPerRun(humanApprovalsRequested, approvalMode);
            }

            if (runCts is not null)
            {
                runRegistry.CompleteRun(roomId, runCts);
            }

            writer.TryComplete();
        }
    }

    /// <summary>
    /// Keeps the reason of a failed run in the room (issue 413): after a reload the transcript would otherwise show
    /// unanswered user messages with no trace of why. Role "system" entries are shown to the user but never fed to
    /// the model or the compactor (see RoomMemoryCompactor.QueryUncompacted). Best effort: a failure here must not
    /// hide the error itself.
    /// </summary>
    private async Task PersistRunErrorAsync(Guid roomId, string message, ILogger logger)
    {
        try
        {
            await using var errorScope = scopeFactory.CreateAsyncScope();
            var db = errorScope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
            db.ChatMessages.Add(new DataChatMessage
            {
                Id = Guid.NewGuid(),
                ChatRoomId = roomId,
                Role = "system",
                SenderName = "Asterly",
                Content = message,
                CreatedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not persist the error of a failed run for room {RoomId}.", roomId);
        }
    }

    /// <summary>
    /// Reads "Watchdog:MaxResumes": how many stalls one run may auto-resume (default 2; 0 disables the watchdog).
    /// </summary>
    internal static int ReadMaxWatchdogResumes(IConfiguration? configuration) =>
        configuration?.GetValue<int?>("Watchdog:MaxResumes") is int resumes and >= 0 ? resumes : 2;

    // ponytail: keyword heuristic on the end of the message; the bot's own @mentions and questions are left alone.
    private static readonly Regex InProgressRegex = new(
        @"\b(proceeding\s+with|let\s+me\s+(now\s+)?(read|check|run|look|start|continue)|next,?\s+I(\s+will|'ll)|I(\s+will|'ll)\s+now|now\s+I(\s+will|'ll)|procedo\s+con|ora\s+procedo|adesso\s+(procedo|passo))\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// Why a persisted bot turn looks unfinished, or null: "tools_without_text" for a tool-only turn, "work_in_progress"
    /// when its last lines announce more work without @mentioning anyone or asking the user anything.
    /// </summary>
    internal static string? UnfinishedTurnKind(string content, int toolCount)
    {
        if (toolCount > 0 && content == ToolsOnlyPlaceholder)
        {
            return "tools_without_text";
        }

        var tail = content.Length > 300 ? content[^300..] : content;
        return !content.Contains('@') && !tail.Contains('?') && InProgressRegex.IsMatch(tail) ? "work_in_progress" : null;
    }

    public bool CancelRoomRun(Guid roomId) => runRegistry.CancelRun(roomId);

    private const string ToolsOnlyPlaceholder = "(tools executed, no text response)";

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

    private static string? ResolveModelName(string? modelId)
    {
        return !string.IsNullOrWhiteSpace(modelId)
            ? TryParseModelName(modelId) ?? modelId
            : null;
    }

    private static string? TryParseModelName(string modelId)
    {
        var parts = modelId.Split('/');
        if (parts.Length >= 2)
        {
            var provider = parts[0].ToLowerInvariant();
            var model = parts[1];
            return $"{provider}/{model}";
        }
        return null;
    }
}

public sealed record TurnToolCall(
    [property: System.Text.Json.Serialization.JsonPropertyName("id")] string Id,
    [property: System.Text.Json.Serialization.JsonPropertyName("name")] string Name,
    [property: System.Text.Json.Serialization.JsonPropertyName("status")] string Status,
    [property: System.Text.Json.Serialization.JsonPropertyName("error"), System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? Error);
