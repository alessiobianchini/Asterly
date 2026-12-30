using System.Threading.Channels;
using Asterly.Api.Data;
using Asterly.Api.Plugins;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;

namespace Asterly.Api.Orchestration;

// Human approval of the orchestrator (moved verbatim out of GroupChatOrchestrator.cs by #988): what an approval request
// shows, waiting for its answer or its timeout, and applying the answer. When a tool needs one is decided in the run loop.
public sealed partial class GroupChatOrchestrator
{
    private async Task<ApprovalResolution> RequestAndWaitForApprovalAsync(
        AsterlyDbContext db,
        Guid roomId,
        BotDefinition bot,
        string title,
        string rationale,
        string impact,
        ChannelWriter<OrchestratorEvent> writer,
        TimeSpan timeout,
        Guid runId,
        CancellationToken runCt,
        string? supervisorReason = null)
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
                    DateTimeOffset.UtcNow,
                    supervisorReason),
                runCt);

            await writer.WriteAsync(
                new OrchestratorStatusEvent(
                    roomId,
                    "waiting_approval",
                    $"Waiting for approval for {bot.Name}...",
                    DateTimeOffset.UtcNow),
                runCt);

            return await waiter.Task.WaitAsync(timeout, runCt);
        }
        catch (TimeoutException)
        {
            // No human decision in time: fail safe, treat as a rejection the run can report.
            runRegistry.RemoveApproval(approval.Id);
            approval.Status = "Expired";
            approval.Comment = $"No decision within {timeout.TotalMinutes:0.###} minutes.";
            approval.ResolvedAt = DateTimeOffset.UtcNow;
            db.AuditEntries.Add(AuditLog.Create(
                "approval.expired", roomId, bot.Name, title, approval.Status, approval.Comment, AuditLog.SystemActor, runId: runId));
            await db.SaveChangesAsync(CancellationToken.None);

            await writer.WriteAsync(
                new OrchestratorStatusEvent(roomId, "approval_expired", $"Approval for {bot.Name} expired: {approval.Comment}", DateTimeOffset.UtcNow),
                runCt);
            return new ApprovalResolution(false, approval.Comment, Expired: true);
        }
        catch
        {
            runRegistry.RemoveApproval(approval.Id);
            approval.Status = "Cancelled";
            approval.ResolvedAt = DateTimeOffset.UtcNow;
            db.AuditEntries.Add(AuditLog.Create(
                "approval.cancelled", roomId, bot.Name, title, approval.Status, "Run stopped while waiting.", AuditLog.SystemActor, runId: runId));
            await db.SaveChangesAsync(CancellationToken.None);
            throw;
        }
    }

    /// <summary>
    /// Reads "Approvals:TimeoutMinutes" (fractions allowed); missing or non-positive values fall back to 30 minutes.
    /// </summary>
    internal static TimeSpan ReadApprovalTimeout(IConfiguration? configuration) =>
        configuration?.GetValue<double?>("Approvals:TimeoutMinutes") is double minutes and > 0
            ? TimeSpan.FromMinutes(minutes)
            : TimeSpan.FromMinutes(30);

    public Task<bool> ResolveApprovalAsync(
        Guid approvalId,
        bool approved,
        string? comment,
        CancellationToken ct = default,
        string? clientIp = null) =>
        ResolveApprovalAsync(approvalId, approved, comment, resolvedByDevice: null, ct, clientIp);

    public async Task<bool> ResolveApprovalAsync(
        Guid approvalId,
        bool approved,
        string? comment,
        string? resolvedByDevice,
        CancellationToken ct = default,
        string? clientIp = null)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();

        var approval = await db.PendingApprovals.FirstOrDefaultAsync(a => a.Id == approvalId, ct);
        if (approval is null ||
            !string.Equals(approval.Status, "Pending", StringComparison.OrdinalIgnoreCase) ||
            !runRegistry.HasPendingApproval(approvalId))
        {
            return false;
        }

        // A live waiter means its run is still the room's active run; read it before the waiter is consumed.
        var runId = runRegistry.ActiveRunId(approval.ChatRoomId);

        // Win the waiter first: with two racing resolves (two tabs, or a resolve against the timeout) only the
        // winner is applied, so only the winner may be persisted and audited. The loser gets false (409) (#291).
        if (!runRegistry.TryResolveApproval(approvalId, approved, comment))
        {
            return false;
        }

        approval.Status = approved ? "Approved" : "Rejected";
        approval.Comment = comment;
        approval.ResolvedAt = DateTimeOffset.UtcNow;
        approval.ResolvedByDevice = resolvedByDevice;
        var resolved = AuditLog.Create(
            "approval.resolved", approval.ChatRoomId, approval.BotName, approval.Title, approval.Status, comment, clientIp: clientIp,
            runId: runId);
        resolved.DeviceLabel = resolvedByDevice;
        db.AuditEntries.Add(resolved);

        await db.SaveChangesAsync(ct);
        scope.ServiceProvider.GetService<AsterlyMetrics>()?.Approval(approved ? "approved" : "rejected");

        return true;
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

    internal static (string Title, string Rationale, string Impact) ExtractApprovalDetails(
        ToolApprovalRequestContent request,
        string botName)
    {
        var fnCall = request.ToolCall as FunctionCallContent;
        var args = fnCall?.Arguments;
        var toolName = fnCall?.Name ?? "tool";
        var title = GetStringArg(args, "title");
        var rationale = GetStringArg(args, "rationale");
        var impact = GetStringArg(args, "impact");

        if (args is { Count: > 0 })
        {
            title ??= $"Approve {toolName} ({botName})";
            if (rationale is null)
            {
                // Show every argument (e.g. issue title and body, shell command) in readable form, secrets masked.
                rationale = SecretRedactor.RedactArguments(args, indented: true);
            }
            impact ??= $"Executes tool '{toolName}' with the specified parameters.";
        }

        if (fnCall?.Exception is not null)
        {
            // The model's tool-call JSON could not be parsed (typically cut off mid-stream): warn the approver.
            title = $"Incomplete arguments: {title ?? $"Approve {toolName} ({botName})"}";
            rationale = $"Warning: the arguments of '{toolName}' could not be parsed and may be incomplete. Reject unless you are sure."
                + (rationale is null ? string.Empty : "\n\n" + rationale);
        }

        // Approval details are persisted and shown in the UI: mask secrets embedded in free text too
        // (before truncating, so a cut cannot hide a secret from the redactor).
        return (
            SecretRedactor.Redact(title ?? $"Approve {botName} action"),
            TruncateRationale(SecretRedactor.Redact(rationale ?? $"Tool '{toolName}' requires human approval.")),
            SecretRedactor.Redact(impact ?? "Proceeds with the proposed action."));
    }

    private const int MaxRationaleChars = 4000;

    private static string TruncateRationale(string rationale) =>
        rationale.Length > MaxRationaleChars
            ? rationale[..MaxRationaleChars] + $"...[truncated at {MaxRationaleChars} characters]"
            : rationale;

    private static string? GetStringArg(IDictionary<string, object?>? args, string key)
    {
        if (args is null || !args.TryGetValue(key, out var value) || value is null)
        {
            return null;
        }

        return value.ToString();
    }
}
