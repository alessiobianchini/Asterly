using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using MAFBot.Api.Orchestration;
using Microsoft.AspNetCore.Http.Features;

namespace MAFBot.Api.Endpoints;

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
        routes.MapPost("/api/rooms/{roomId:guid}/chat", StreamRoomChatAsync);

        routes.MapPost("/api/rooms/{roomId:guid}/stop", (
            Guid roomId,
            IGroupChatOrchestrator orchestrator) =>
        {
            var cancelled = orchestrator.CancelRoomRun(roomId);
            return Results.Ok(new StopRunResponse(cancelled));
        });

        routes.MapGet("/api/rooms/{roomId:guid}/status", (
            Guid roomId,
            InMemoryRunRegistry runRegistry) =>
        {
            return Results.Ok(new RoomRunStatusResponse(runRegistry.IsRunActive(roomId)));
        });

        routes.MapPost("/api/approvals/{approvalId:guid}/resolve", async (
            Guid approvalId,
            ResolveApprovalRequest request,
            IGroupChatOrchestrator orchestrator,
            CancellationToken ct) =>
        {
            var resolved = await orchestrator.ResolveApprovalAsync(
                approvalId,
                request.Approved,
                request.Comment,
                ct);

            return resolved
                ? Results.Ok(new ResolveApprovalResponse(approvalId, request.Approved, true))
                : Results.NotFound(new { error = "Pending approval was not found." });
        });

        return routes;
    }

    private static async Task StreamRoomChatAsync(
        Guid roomId,
        ChatTurnRequest request,
        IGroupChatOrchestrator orchestrator,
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

        httpContext.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();

        var response = httpContext.Response;
        response.StatusCode = StatusCodes.Status200OK;
        response.Headers.ContentType = "text/event-stream";
        response.Headers.CacheControl = "no-cache";
        response.Headers.Connection = "keep-alive";

        var currentRunId = Guid.Empty;

        try
        {
            await foreach (var evt in orchestrator.RunRoomTurnAsync(roomId, request.Message.Trim(), ct))
            {
                if (evt is RunStartedEvent started)
                {
                    currentRunId = started.UserMessageId;
                }

                var payload = MapToAguiPayload(evt, currentRunId);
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
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Client disconnected from the SSE stream.
        }
    }

    private static object? MapToAguiPayload(OrchestratorEvent evt, Guid currentRunId) => evt switch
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
        BotMessageEndEvent e => new
        {
            type = "TEXT_MESSAGE_END",
            messageId = e.MessageId,
            botId = e.BotId,
            botName = e.BotName,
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
                impact = e.Impact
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
            timestamp = e.Timestamp
        },
        RunErrorEvent e => new
        {
            type = "RUN_ERROR",
            message = e.Error,
            threadId = e.RoomId,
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
            timestamp = e.Timestamp
        },
        _ => null
    };

    public sealed record ChatTurnRequest(string Message);
    public sealed record StopRunResponse(bool Cancelled);
    public sealed record RoomRunStatusResponse(bool IsRunning);
    public sealed record ResolveApprovalRequest(bool Approved, string? Comment);
    public sealed record ResolveApprovalResponse(Guid ApprovalId, bool Approved, bool Resolved);
}
