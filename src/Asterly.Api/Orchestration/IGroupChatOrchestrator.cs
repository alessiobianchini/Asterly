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

    /// <summary>
    /// Resolves an approval and records which device credential decided it (issue 1007). Null means the owner token.
    /// The default forwards to the overload without a device, so an implementation that predates this keeps working.
    /// </summary>
    Task<bool> ResolveApprovalAsync(
        Guid approvalId,
        bool approved,
        string? comment,
        string? resolvedByDevice,
        CancellationToken ct = default,
        string? clientIp = null) =>
        ResolveApprovalAsync(approvalId, approved, comment, ct, clientIp);

    bool CancelRoomRun(Guid roomId);
}
