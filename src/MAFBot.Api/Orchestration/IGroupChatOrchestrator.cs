namespace MAFBot.Api.Orchestration;

/// <summary>
/// Coordinates multi-bot group chat turns, speaker selection, HITL approvals, and run cancellation.
/// </summary>
public interface IGroupChatOrchestrator
{
    IAsyncEnumerable<OrchestratorEvent> RunRoomTurnAsync(
        Guid roomId,
        string userMessage,
        CancellationToken ct = default);

    Task<bool> ResolveApprovalAsync(
        Guid approvalId,
        bool approved,
        string? comment,
        CancellationToken ct = default);

    bool CancelRoomRun(Guid roomId);
}
