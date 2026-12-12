namespace Asterly.Api.Orchestration;

/// <summary>
/// Coordinates multi-bot group chat turns, speaker selection, HITL approvals, and run cancellation.
/// </summary>
public interface IGroupChatOrchestrator
{
    IAsyncEnumerable<OrchestratorEvent> RunRoomTurnAsync(
        Guid roomId,
        string userMessage,
        CancellationToken ct = default,
        bool replaceActiveRun = false,
        string senderName = "User");

    Task<bool> ResolveApprovalAsync(
        Guid approvalId,
        bool approved,
        string? comment,
        CancellationToken ct = default,
        string? clientIp = null);

    bool CancelRoomRun(Guid roomId);
}
