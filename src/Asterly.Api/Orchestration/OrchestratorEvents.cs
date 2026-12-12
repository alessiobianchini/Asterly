namespace Asterly.Api.Orchestration;

/// <summary>
/// Base event emitted during a multi-bot room orchestration run.
/// </summary>
public abstract record OrchestratorEvent(Guid RoomId, DateTimeOffset Timestamp);

/// <summary>
/// Emitted when a room turn starts and the user message has been persisted.
/// </summary>
public sealed record RunStartedEvent(
    Guid RoomId,
    Guid UserMessageId,
    DateTimeOffset Timestamp) : OrchestratorEvent(RoomId, Timestamp);

/// <summary>
/// Emitted when a selected bot begins streaming a response.
/// </summary>
public sealed record BotMessageStartEvent(
    Guid RoomId,
    Guid MessageId,
    Guid BotId,
    string BotName,
    string AvatarIcon,
    string AvatarColor,
    DateTimeOffset Timestamp) : OrchestratorEvent(RoomId, Timestamp);

/// <summary>
/// Emitted for each streamed text chunk from the active bot.
/// </summary>
public sealed record BotMessageDeltaEvent(
    Guid RoomId,
    Guid MessageId,
    Guid BotId,
    string Delta,
    DateTimeOffset Timestamp) : OrchestratorEvent(RoomId, Timestamp);

public sealed record BotReasoningDeltaEvent(
    Guid RoomId,
    Guid MessageId,
    Guid BotId,
    string Delta,
    DateTimeOffset Timestamp) : OrchestratorEvent(RoomId, Timestamp);

/// <summary>
/// Emitted when the active bot finishes its message and it is persisted.
/// </summary>
public sealed record BotMessageEndEvent(
    Guid RoomId,
    Guid MessageId,
    Guid BotId,
    string BotName,
    string Content,
    string? ModelName,
    long? TokenCount,
    DateTimeOffset Timestamp) : OrchestratorEvent(RoomId, Timestamp);

/// <summary>
/// Emitted to report orchestrator phase transitions (speaker selection, HITL pause, etc.).
/// </summary>
public sealed record OrchestratorStatusEvent(
    Guid RoomId,
    string Status,
    string? Detail,
    DateTimeOffset Timestamp) : OrchestratorEvent(RoomId, Timestamp);

/// <summary>
/// Emitted when a bot action or response requires Human-in-the-Loop (HITL) approval.
/// </summary>
public sealed record ApprovalRequiredEvent(
    Guid RoomId,
    Guid ApprovalId,
    Guid BotId,
    string BotName,
    string Title,
    string Rationale,
    string Impact,
    DateTimeOffset Timestamp,
    string? SupervisorReason = null) : OrchestratorEvent(RoomId, Timestamp);

/// <summary>
/// The only event of a run refused because the room already has an active run (and replacing it was not requested).
/// </summary>
public sealed record RoomBusyEvent(Guid RoomId, DateTimeOffset Timestamp) : OrchestratorEvent(RoomId, Timestamp);

/// <summary>
/// Emitted when the orchestration round completes normally, reaches max turns, or is aborted/cancelled.
/// </summary>
public sealed record RunFinishedEvent(
    Guid RoomId,
    string Reason,
    int TurnsCompleted,
    DateTimeOffset Timestamp,
    bool LimitReached = false) : OrchestratorEvent(RoomId, Timestamp);

/// <summary>
/// Emitted when an unexpected error prevents the orchestration run from continuing.
/// </summary>
public sealed record RunErrorEvent(
    Guid RoomId,
    string Error,
    DateTimeOffset Timestamp) : OrchestratorEvent(RoomId, Timestamp);

/// <summary>
/// Emitted when a bot invokes a tool during a turn.
/// </summary>
public sealed record ToolCallStartEvent(
    Guid RoomId,
    Guid ParentMessageId,
    string ToolCallId,
    string ToolCallName,
    DateTimeOffset Timestamp) : OrchestratorEvent(RoomId, Timestamp);

/// <summary>
/// Emitted when a bot finishes executing a tool call.
/// </summary>
public sealed record ToolCallEndEvent(
    Guid RoomId,
    Guid ParentMessageId,
    string ToolCallId,
    string ToolCallName,
    DateTimeOffset Timestamp,
    string Status = "done",
    string? Error = null,
    string? Arguments = null,
    bool ArgumentsTruncated = false,
    long? DurationMs = null) : OrchestratorEvent(RoomId, Timestamp);

/// <summary>Arguments of a tool call as sent to the client: secrets masked, length capped.</summary>
public static class ToolCallArguments
{
    public const int MaxLength = 4000;

    public readonly record struct Result(string Json, bool Truncated);

    public static Result Format(IDictionary<string, object?>? arguments)
    {
        var json = Plugins.SecretRedactor.RedactArguments(arguments);
        return json.Length <= MaxLength ? new Result(json, false) : new Result(json[..MaxLength], true);
    }
}
