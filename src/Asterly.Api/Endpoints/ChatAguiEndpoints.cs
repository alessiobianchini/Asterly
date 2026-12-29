using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Asterly.Api.Data;
using Asterly.Api.Orchestration;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;

namespace Asterly.Api.Endpoints;

/// <summary>
/// AG-UI Server-Sent Events (SSE) chat streaming, run cancellation, and HITL approval resolution endpoints.
/// </summary>
public static class ChatAguiEndpoints
{
    private static readonly JsonSerializerOptions SseJsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static IEndpointRouteBuilder MapChatAguiEndpoints(this IEndpointRouteBuilder routes)
    {
        routes.MapPost("/api/rooms/{roomId:guid}/chat", StreamRoomChatAsync)
            .RequireRateLimiting(Security.AccessControl.ChatRateLimitPolicy);

        routes.MapPost("/api/rooms/{roomId:guid}/stop", (
            Guid roomId,
            IGroupChatOrchestrator orchestrator) =>
        {
            var cancelled = orchestrator.CancelRoomRun(roomId);
            return Results.Ok(new StopRunResponse(cancelled));
        });

        routes.MapGet("/api/rooms/{roomId:guid}/status", (
            Guid roomId,
            InMemoryRunRegistry runRegistry,
            LiveTurnTracker liveTurns) =>
        {
            var running = runRegistry.IsRunActive(roomId);
            return Results.Ok(new RoomRunStatusResponse(running, running ? liveTurns.Get(roomId) : null));
        });

        // A queued message belongs to the user until the run reads it: it can be rewritten or dropped (issue 553).
        routes.MapPatch("/api/rooms/{roomId:guid}/messages/{messageId:guid}", EditQueuedMessageAsync)
            .RequireRateLimiting(Security.AccessControl.ChatRateLimitPolicy);

        routes.MapDelete("/api/rooms/{roomId:guid}/messages/{messageId:guid}", RemoveQueuedMessageAsync)
            .RequireRateLimiting(Security.AccessControl.ChatRateLimitPolicy);

        routes.MapPost("/api/approvals/{approvalId:guid}/resolve", async (
            Guid approvalId,
            ResolveApprovalRequest request,
            IGroupChatOrchestrator orchestrator,
            HttpContext httpContext,
            CancellationToken ct) =>
        {
            var resolved = await orchestrator.ResolveApprovalAsync(
                approvalId,
                request.Approved,
                request.Comment,
                httpContext.RequestServices.GetRequiredService<Security.RequestCredentialAccessor>().Current?.DeviceLabel,
                ct,
                httpContext.Connection.RemoteIpAddress?.ToString());

            return resolved
                ? Results.Ok(new ResolveApprovalResponse(approvalId, request.Approved, true))
                : Results.NotFound(new { error = "Pending approval was not found." });
        }).RequireRateLimiting(Security.AccessControl.ChatRateLimitPolicy);

        return routes;
    }

    /// <summary>Maximum length of one chat message, in characters (#294).</summary>
    public const int MaxMessageLength = 100000;

    private static async Task StreamRoomChatAsync(
        Guid roomId,
        ChatTurnRequest request,
        IGroupChatOrchestrator orchestrator,
        InMemoryRunRegistry runRegistry,
        AsterlyDbContext db,
        HttpContext httpContext,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Message))
        {
            httpContext.Response.StatusCode = StatusCodes.Status400BadRequest;
            await httpContext.Response.WriteAsJsonAsync(
                new { error = "Message is required." },
                SseJsonOptions,
                ct);
            return;
        }

        var message = request.Message.Trim();
        if (message.Length > MaxMessageLength)
        {
            httpContext.Response.StatusCode = StatusCodes.Status400BadRequest;
            await httpContext.Response.WriteAsJsonAsync(
                new { error = $"Message is too long: the maximum is {MaxMessageLength} characters." },
                SseJsonOptions,
                ct);
            return;
        }

        // An unknown room is a 404 before any stream starts, not a 200 stream carrying RUN_ERROR (#293).
        if (!await db.ChatRooms.AnyAsync(r => r.Id == roomId, ct))
        {
            httpContext.Response.StatusCode = StatusCodes.Status404NotFound;
            await httpContext.Response.WriteAsJsonAsync(new { error = "Room was not found." }, SseJsonOptions, ct);
            return;
        }

        // A message sent while a run is active is stored now and joins that run at its next turn boundary (issue 375).
        if (!request.ReplaceActiveRun && runRegistry.IsRunActive(roomId))
        {
            var queuedMessage = new Data.ChatMessage
            {
                Id = Guid.NewGuid(),
                ChatRoomId = roomId,
                Role = "user",
                SenderName = "User",
                Content = message,
                CreatedAt = DateTimeOffset.UtcNow,
            };
            db.ChatMessages.Add(queuedMessage);
            await db.SaveChangesAsync(ct);
            if (runRegistry.TryEnqueueUserMessage(roomId, queuedMessage))
            {
                httpContext.Response.StatusCode = StatusCodes.Status202Accepted;
                await httpContext.Response.WriteAsJsonAsync(new { queued = true, messageId = queuedMessage.Id }, SseJsonOptions, ct);
                return;
            }

            // The run ended meanwhile: drop the stored copy and start a normal run with the message.
            db.ChatMessages.Remove(queuedMessage);
            await db.SaveChangesAsync(ct);
        }

        var currentRunId = Guid.Empty;
        await using var events = orchestrator
            .RunRoomTurnAsync(roomId, message, ct, request.ReplaceActiveRun)
            .GetAsyncEnumerator(ct);

        try
        {
            // The first event decides the status code: a busy room is refused before any SSE header is sent.
            if (!await events.MoveNextAsync())
            {
                return;
            }

            if (events.Current is RoomBusyEvent)
            {
                httpContext.Response.StatusCode = StatusCodes.Status409Conflict;
                await httpContext.Response.WriteAsJsonAsync(
                    new { error = "Room is busy: a run is already in progress (possibly in another tab). Stop it or replace it." },
                    SseJsonOptions,
                    ct);
                return;
            }

            httpContext.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();

            var response = httpContext.Response;
            response.StatusCode = StatusCodes.Status200OK;
            response.Headers.ContentType = "text/event-stream";
            response.Headers.CacheControl = "no-cache";
            response.Headers.Connection = "keep-alive";

            do
            {
                var evt = events.Current;
                if (evt is RunStartedEvent started)
                {
                    currentRunId = started.UserMessageId;
                }

                var unread = evt is RunFinishedEvent or RunErrorEvent ? runRegistry.TakeUnreadQueuedMessageIds(roomId, currentRunId) : null;
                var payload = MapToAguiPayload(evt, currentRunId, unread);
                if (payload is null)
                {
                    continue;
                }

                var json = JsonSerializer.Serialize(payload, SseJsonOptions);
                var frame = $"data: {json}\n\n";
                var bytes = Encoding.UTF8.GetBytes(frame);
                await response.Body.WriteAsync(bytes, ct);
                await response.Body.FlushAsync(ct);
            }
            while (await events.MoveNextAsync());
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Client disconnected from the SSE stream.
        }
    }

    /// <summary>
    /// Rewrites a message that is still waiting for the run to read it. The queue instance is updated first, under
    /// the registry lock, so a concurrent drain either wins (we get a conflict and write nothing) or reads the new
    /// text; the stored row follows. If the row cannot be saved the queue is put back, unless the run has already
    /// read it, in which case the 500 says so instead of pretending nothing happened (issue 553).
    /// </summary>
    private static async Task EditQueuedMessageAsync(
        Guid roomId,
        Guid messageId,
        EditQueuedMessageRequest request,
        InMemoryRunRegistry runRegistry,
        AsterlyDbContext db,
        HttpContext httpContext,
        CancellationToken ct)
    {
        if (request.Content is null)
        {
            await WriteErrorAsync(httpContext, StatusCodes.Status400BadRequest, "Message is required.", ct);
            return;
        }

        var content = request.Content.Trim();
        if (content.Length == 0)
        {
            await WriteErrorAsync(httpContext, StatusCodes.Status400BadRequest, "Message is required.", ct);
            return;
        }

        if (content.Length > MaxMessageLength)
        {
            await WriteErrorAsync(httpContext, StatusCodes.Status400BadRequest,
                $"Message is too long: the maximum is {MaxMessageLength} characters.", ct);
            return;
        }

        // A stale tab must not overwrite a change it never saw, so the caller states what it was editing (issue 553).
        if (request.ExpectedContent is null)
        {
            await WriteErrorAsync(httpContext, StatusCodes.Status400BadRequest,
                "expectedContent is required: send the text you are replacing.", ct);
            return;
        }

        if (!await db.ChatRooms.AnyAsync(r => r.Id == roomId, ct))
        {
            await WriteErrorAsync(httpContext, StatusCodes.Status404NotFound, "Room was not found.", ct);
            return;
        }

        var stored = await db.ChatMessages.FirstOrDefaultAsync(m => m.Id == messageId && m.ChatRoomId == roomId, ct);
        if (stored is null || stored.Role != "user")
        {
            await WriteErrorAsync(httpContext, StatusCodes.Status404NotFound, "Message was not found in this room.", ct);
            return;
        }

        var status = runRegistry.TryUpdateQueuedMessage(roomId, messageId, request.ExpectedContent, content);
        if (status != QueuedMessageEditStatus.Applied)
        {
            await WriteConflictAsync(httpContext, status, ct);
            return;
        }

        stored.Content = content;
        // One save for both the new text and its audit row: splitting them could 500 an edit that did persist.
        db.AuditEntries.Add(AuditLog.Create(
            "chat.queued_message_edited",
            roomId,
            botName: null,
            target: messageId.ToString(),
            outcome: "updated",
            detail: $"Replaced a queued message of {request.ExpectedContent.Length} characters with one of {content.Length} characters before the run read it.",
            clientIp: httpContext.Connection.RemoteIpAddress?.ToString()));

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // Undo the queue change only while the message is still there; if the run took it in the meantime the
            // bots read the new text and a revert would make the transcript lie about what they saw.
            var restored = runRegistry.TryUpdateQueuedMessage(roomId, messageId, content, request.ExpectedContent);
            var outcome = restored == QueuedMessageEditStatus.Applied
                ? "The change was rolled back."
                : "The run may already have read the new text, so it was not rolled back.";
            await WriteErrorAsync(httpContext, StatusCodes.Status500InternalServerError,
                $"The message could not be saved: {outcome}", ct);
            return;
        }

        httpContext.Response.StatusCode = StatusCodes.Status200OK;
        await httpContext.Response.WriteAsJsonAsync(new { updated = true, messageId, content }, SseJsonOptions, ct);
    }

    /// <summary>
    /// Drops a still-queued message so the run never reads it and its final event cannot report it as undelivered.
    /// </summary>
    private static async Task RemoveQueuedMessageAsync(
        Guid roomId,
        Guid messageId,
        InMemoryRunRegistry runRegistry,
        AsterlyDbContext db,
        HttpContext httpContext,
        CancellationToken ct)
    {
        if (!await db.ChatRooms.AnyAsync(r => r.Id == roomId, ct))
        {
            await WriteErrorAsync(httpContext, StatusCodes.Status404NotFound, "Room was not found.", ct);
            return;
        }

        var stored = await db.ChatMessages.FirstOrDefaultAsync(m => m.Id == messageId && m.ChatRoomId == roomId, ct);
        if (stored is null || stored.Role != "user")
        {
            await WriteErrorAsync(httpContext, StatusCodes.Status404NotFound, "Message was not found in this room.", ct);
            return;
        }

        var status = runRegistry.TryRemoveQueuedMessage(roomId, messageId);
        if (status != QueuedMessageEditStatus.Applied)
        {
            await WriteConflictAsync(httpContext, status, ct);
            return;
        }

        // Deliberately no rollback of the removal if the save fails: the message is out of the queue (so the bots
        // will not act on text the user withdrew) and still visible in the transcript, which is the safe half of
        // the split. Re-adding it to the queue could make the run read deleted text.
        var removedLength = stored.Content.Length;
        db.ChatMessages.Remove(stored);
        db.AuditEntries.Add(AuditLog.Create(
            "chat.queued_message_deleted",
            roomId,
            botName: null,
            target: messageId.ToString(),
            outcome: "deleted",
            detail: $"Removed a queued message of {removedLength} characters before the run read it.",
            clientIp: httpContext.Connection.RemoteIpAddress?.ToString()));
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            await WriteErrorAsync(httpContext, StatusCodes.Status500InternalServerError,
                "The message could not be removed from the history, but it is no longer queued: the bots will not read it.", ct);
            return;
        }

        httpContext.Response.StatusCode = StatusCodes.Status200OK;
        await httpContext.Response.WriteAsJsonAsync(new { removed = true, messageId }, SseJsonOptions, ct);
    }

    private static Task WriteErrorAsync(HttpContext httpContext, int statusCode, string error, CancellationToken ct)
    {
        httpContext.Response.StatusCode = statusCode;
        return httpContext.Response.WriteAsJsonAsync(new { error }, SseJsonOptions, ct);
    }

    /// <summary>409 with a machine-readable reason, so the UI never has to match on the wording.</summary>
    private static Task WriteConflictAsync(HttpContext httpContext, QueuedMessageEditStatus status, CancellationToken ct)
    {
        var (reason, error) = status switch
        {
            QueuedMessageEditStatus.Changed => ("changed", "The message changed since you loaded it."),
            QueuedMessageEditStatus.AlreadyRead => ("already-read", "The bots already read this message."),
            _ => ("not-queued", "This message is not queued anymore."),
        };

        httpContext.Response.StatusCode = StatusCodes.Status409Conflict;
        return httpContext.Response.WriteAsJsonAsync(new { reason, error }, SseJsonOptions, ct);
    }

    internal static object? MapToAguiPayload(OrchestratorEvent evt, Guid currentRunId, IReadOnlyList<Guid>? unreadQueuedMessageIds = null) => evt switch
    {
        RunStartedEvent e => new
        {
            type = "RUN_STARTED",
            threadId = e.RoomId,
            runId = e.UserMessageId,
            timestamp = e.Timestamp
        },
        BotMessageStartEvent e => new
        {
            type = "TEXT_MESSAGE_START",
            messageId = e.MessageId,
            role = "assistant",
            botId = e.BotId,
            botName = e.BotName,
            avatarIcon = e.AvatarIcon,
            avatarColor = e.AvatarColor,
            timestamp = e.Timestamp
        },
        BotMessageDeltaEvent e => new
        {
            type = "TEXT_MESSAGE_CONTENT",
            messageId = e.MessageId,
            delta = e.Delta,
            timestamp = e.Timestamp
        },
        BotReasoningDeltaEvent e => new
        {
            type = "CUSTOM",
            name = "REASONING_DELTA",
            value = new
            {
                messageId = e.MessageId,
                botId = e.BotId,
                delta = e.Delta
            },
            timestamp = e.Timestamp
        },
        BotMessageEndEvent e => new
        {
            type = "TEXT_MESSAGE_END",
            messageId = e.MessageId,
            botId = e.BotId,
            botName = e.BotName,
            content = e.Content,
            modelName = e.ModelName,
            tokenCount = e.TokenCount,
            timestamp = e.Timestamp
        },
        OrchestratorStatusEvent e => new
        {
            type = "CUSTOM",
            name = "ORCHESTRATOR_STATUS",
            value = new
            {
                status = e.Status,
                detail = e.Detail
            },
            timestamp = e.Timestamp
        },
        ApprovalRequiredEvent e => new
        {
            type = "CUSTOM",
            name = "APPROVAL_REQUIRED",
            value = new
            {
                approvalId = e.ApprovalId,
                roomId = e.RoomId,
                botId = e.BotId,
                botName = e.BotName,
                title = e.Title,
                rationale = e.Rationale,
                impact = e.Impact,
                supervisorReason = e.SupervisorReason
            },
            timestamp = e.Timestamp
        },
        RunFinishedEvent e => new
        {
            type = "RUN_FINISHED",
            threadId = e.RoomId,
            runId = currentRunId,
            reason = e.Reason,
            turnsCompleted = e.TurnsCompleted,
            limitReached = e.LimitReached,
            unreadQueuedMessageIds = unreadQueuedMessageIds ?? [],
            timestamp = e.Timestamp
        },
        RunErrorEvent e => new
        {
            type = "RUN_ERROR",
            message = e.Error,
            threadId = e.RoomId,
            unreadQueuedMessageIds = unreadQueuedMessageIds ?? [],
            timestamp = e.Timestamp
        },
        ToolCallStartEvent e => new
        {
            type = "TOOL_CALL_START",
            toolCallId = e.ToolCallId,
            toolCallName = e.ToolCallName,
            parentMessageId = e.ParentMessageId,
            timestamp = e.Timestamp
        },
        ToolCallEndEvent e => new
        {
            type = "TOOL_CALL_END",
            toolCallId = e.ToolCallId,
            toolCallName = e.ToolCallName,
            parentMessageId = e.ParentMessageId,
            status = e.Status,
            error = e.Error,
            arguments = e.Arguments,
            argumentsTruncated = e.ArgumentsTruncated,
            durationMs = e.DurationMs,
            timestamp = e.Timestamp
        },
        _ => null
    };

    /// <param name="ReplaceActiveRun">True cancels a run already active in the room; otherwise such a request gets 409.</param>
    public sealed record ChatTurnRequest(string Message, bool ReplaceActiveRun = false);
    /// <param name="Content">The new text of the queued message.</param>
    /// <param name="ExpectedContent">The text the caller started from; a stale tab cannot overwrite a change it never saw (issue 553).</param>
    public sealed record EditQueuedMessageRequest(string? Content, string? ExpectedContent);
    public sealed record StopRunResponse(bool Cancelled);
    /// <param name="ActiveTurn">The turn streaming right now (agent and partial output), so a reloaded client can reattach.</param>
    public sealed record RoomRunStatusResponse(bool IsRunning, LiveTurn? ActiveTurn = null);
    public sealed record ResolveApprovalRequest(bool Approved, string? Comment);
    public sealed record ResolveApprovalResponse(Guid ApprovalId, bool Approved, bool Resolved);
}
