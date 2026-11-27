using System.Runtime.CompilerServices;
using System.Text;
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
    MafBotDbContext db,
    IRuntimeAgentFactory agentFactory,
    SpeakerSelector speakerSelector,
    InMemoryRunRegistry runRegistry) : IGroupChatOrchestrator
{
    public async IAsyncEnumerable<OrchestratorEvent> RunRoomTurnAsync(
        Guid roomId,
        string userMessage,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var channel = Channel.CreateUnbounded<OrchestratorEvent>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = true
        });

        var executionTask = ExecuteRunAsync(roomId, userMessage, channel.Writer, ct);

        await foreach (var evt in channel.Reader.ReadAllAsync(ct))
        {
            yield return evt;
        }

        await executionTask;
    }

    private async Task ExecuteRunAsync(
        Guid roomId,
        string userMessage,
        ChannelWriter<OrchestratorEvent> writer,
        CancellationToken ct)
    {
        CancellationTokenSource? runCts = null;
        var turnsCompleted = 0;

        try
        {
            var room = await db.ChatRooms
                .Include(r => r.RoomBots)
                    .ThenInclude(rb => rb.BotDefinition)
                        .ThenInclude(b => b.LlmEndpoint)
                .FirstOrDefaultAsync(r => r.Id == roomId, ct);

            if (room is null)
            {
                await writer.WriteAsync(
                    new RunErrorEvent(roomId, $"Room '{roomId}' was not found.", DateTimeOffset.UtcNow),
                    ct);
                return;
            }

            var defaultEndpoint = await db.LlmEndpoints
                .OrderByDescending(e => e.IsDefault)
                .FirstOrDefaultAsync(ct);

            if (defaultEndpoint is null)
            {
                await writer.WriteAsync(
                    new RunErrorEvent(roomId, "No LLM endpoint is configured.", DateTimeOffset.UtcNow),
                    ct);
                return;
            }

            var enabledBots = room.RoomBots
                .OrderBy(rb => rb.DisplayOrder)
                .Select(rb => rb.BotDefinition)
                .Where(b => b.IsEnabled)
                .ToList();

            runCts = runRegistry.RegisterRun(roomId, ct);
            var runCt = runCts.Token;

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

            var history = await db.ChatMessages
                .Where(m => m.ChatRoomId == roomId)
                .OrderBy(m => m.CreatedAt)
                .ToListAsync(runCt);

            var maxTurns = room.MaxConsecutiveTurns > 0 ? room.MaxConsecutiveTurns : 6;

            for (var turn = 0; turn < maxTurns; turn++)
            {
                runCt.ThrowIfCancellationRequested();

                BotDefinition? nextBot = null;
                if (turn == 0)
                {
                    nextBot = speakerSelector.ExtractMentionedBot(userMessage, enabledBots);
                }

                if (nextBot is null)
                {
                    await writer.WriteAsync(
                        new OrchestratorStatusEvent(
                            roomId,
                            "selecting_speaker",
                            "Selecting next speaker...",
                            DateTimeOffset.UtcNow),
                        runCt);

                    nextBot = await speakerSelector.SelectNextBotAsync(enabledBots, history, defaultEndpoint, runCt);
                    if (nextBot is null)
                    {
                        await writer.WriteAsync(
                            new RunFinishedEvent(roomId, "Orchestrator finished", turnsCompleted, DateTimeOffset.UtcNow),
                            runCt);
                        return;
                    }
                }

                var botEndpoint = nextBot.LlmEndpoint ?? defaultEndpoint;
                var agent = agentFactory.CreateAgent(nextBot, botEndpoint);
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

                var turnMessages = BuildMeaiMessages(history);
                var contentBuilder = new StringBuilder();
                var approvalRequests = new List<ToolApprovalRequestContent>();

                await foreach (var update in agent.RunStreamingAsync(turnMessages, cancellationToken: runCt))
                {
                    if (!string.IsNullOrEmpty(update.Text))
                    {
                        contentBuilder.Append(update.Text);
                        await writer.WriteAsync(
                            new BotMessageDeltaEvent(
                                roomId,
                                messageId,
                                nextBot.Id,
                                update.Text,
                                DateTimeOffset.UtcNow),
                            runCt);
                    }

                    foreach (var content in update.Contents)
                    {
                        if (content is ToolApprovalRequestContent approvalRequest)
                        {
                            approvalRequests.Add(approvalRequest);
                        }
                    }
                }

                if (approvalRequests.Count > 0)
                {
                    foreach (var request in approvalRequests)
                    {
                        var (title, rationale, impact) = ExtractApprovalDetails(request, nextBot.Name);
                        var approval = CreatePendingApproval(roomId, nextBot, title, rationale, impact);
                        db.PendingApprovals.Add(approval);
                        await db.SaveChangesAsync(runCt);

                        var waiter = runRegistry.RegisterApproval(approval.Id);

                        await writer.WriteAsync(
                            new ApprovalRequiredEvent(
                                roomId,
                                approval.Id,
                                nextBot.Id,
                                nextBot.Name,
                                title,
                                rationale,
                                impact,
                                DateTimeOffset.UtcNow),
                            runCt);

                        await writer.WriteAsync(
                            new OrchestratorStatusEvent(
                                roomId,
                                "waiting_approval",
                                $"Waiting for approval for {nextBot.Name}...",
                                DateTimeOffset.UtcNow),
                            runCt);

                        ApprovalResolution resolution;
                        try
                        {
                            resolution = await waiter.Task.WaitAsync(runCt);
                        }
                        catch
                        {
                            runRegistry.RemoveApproval(approval.Id);
                            throw;
                        }

                        if (!resolution.Approved)
                        {
                            await writer.WriteAsync(
                                new RunFinishedEvent(roomId, "Approval rejected", turnsCompleted, DateTimeOffset.UtcNow),
                                runCt);
                            return;
                        }

                        var followUpMessages = new List<MeaiChatMessage>(turnMessages)
                        {
                            new(ChatRole.Assistant, [request]),
                            new(ChatRole.User, [request.CreateResponse(true, resolution.Comment)])
                        };

                        await foreach (var followUp in agent.RunStreamingAsync(followUpMessages, cancellationToken: runCt))
                        {
                            if (!string.IsNullOrEmpty(followUp.Text))
                            {
                                contentBuilder.Append(followUp.Text);
                                await writer.WriteAsync(
                                    new BotMessageDeltaEvent(
                                        roomId,
                                        messageId,
                                        nextBot.Id,
                                        followUp.Text,
                                        DateTimeOffset.UtcNow),
                                    runCt);
                            }
                        }
                    }
                }
                else if (nextBot.ApprovalPolicy == ApprovalPolicy.Always)
                {
                    var draftContent = contentBuilder.ToString();
                    var approval = CreatePendingApproval(
                        roomId,
                        nextBot,
                        $"Approve {nextBot.Name} response",
                        string.IsNullOrWhiteSpace(draftContent) ? "Bot generated a response." : draftContent,
                        "Response will be posted to the group chat.");

                    db.PendingApprovals.Add(approval);
                    await db.SaveChangesAsync(runCt);

                    var waiter = runRegistry.RegisterApproval(approval.Id);

                    await writer.WriteAsync(
                        new ApprovalRequiredEvent(
                            roomId,
                            approval.Id,
                            nextBot.Id,
                            nextBot.Name,
                            approval.Title,
                            approval.Rationale,
                            approval.Impact,
                            DateTimeOffset.UtcNow),
                        runCt);

                    await writer.WriteAsync(
                        new OrchestratorStatusEvent(
                            roomId,
                            "waiting_approval",
                            $"Waiting for approval for {nextBot.Name}...",
                            DateTimeOffset.UtcNow),
                        runCt);

                    ApprovalResolution resolution;
                    try
                    {
                        resolution = await waiter.Task.WaitAsync(runCt);
                    }
                    catch
                    {
                        runRegistry.RemoveApproval(approval.Id);
                        throw;
                    }

                    if (!resolution.Approved)
                    {
                        await writer.WriteAsync(
                            new RunFinishedEvent(roomId, "Approval rejected", turnsCompleted, DateTimeOffset.UtcNow),
                            runCt);
                        return;
                    }
                }

                var finalContent = contentBuilder.ToString();
                var botMsg = new DataChatMessage
                {
                    Id = messageId,
                    ChatRoomId = roomId,
                    Role = "assistant",
                    BotDefinitionId = nextBot.Id,
                    SenderName = nextBot.Name,
                    Content = finalContent,
                    CreatedAt = DateTimeOffset.UtcNow
                };

                db.ChatMessages.Add(botMsg);
                await db.SaveChangesAsync(runCt);
                history.Add(botMsg);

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
            }

            await writer.WriteAsync(
                new RunFinishedEvent(roomId, "Max consecutive turns reached", turnsCompleted, DateTimeOffset.UtcNow),
                runCt);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            await writer.WriteAsync(
                new RunFinishedEvent(roomId, "Cancelled", turnsCompleted, DateTimeOffset.UtcNow),
                ct);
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

    public async Task<bool> ResolveApprovalAsync(
        Guid approvalId,
        bool approved,
        string? comment,
        CancellationToken ct = default)
    {
        var approval = await db.PendingApprovals.FirstOrDefaultAsync(a => a.Id == approvalId, ct);
        if (approval is null || !string.Equals(approval.Status, "Pending", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        approval.Status = approved ? "Approved" : "Rejected";
        approval.Comment = comment;
        approval.ResolvedAt = DateTimeOffset.UtcNow;

        await db.SaveChangesAsync(ct);

        runRegistry.TryResolveApproval(approvalId, approved, comment);
        return true;
    }

    public bool CancelRoomRun(Guid roomId) => runRegistry.CancelRun(roomId);

    private static List<MeaiChatMessage> BuildMeaiMessages(IReadOnlyList<DataChatMessage> history)
    {
        var result = new List<MeaiChatMessage>(history.Count);
        foreach (var msg in history)
        {
            var role = string.Equals(msg.Role, "user", StringComparison.OrdinalIgnoreCase)
                ? ChatRole.User
                : ChatRole.Assistant;

            result.Add(new MeaiChatMessage(role, msg.Content)
            {
                AuthorName = msg.SenderName
            });
        }

        return result;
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
        var title = GetStringArg(args, "title") ?? $"Approve {botName} action";
        var rationale = GetStringArg(args, "rationale") ?? $"Tool '{toolName}' requires human approval.";
        var impact = GetStringArg(args, "impact") ?? "Proceeds with the proposed action.";
        return (title, rationale, impact);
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
