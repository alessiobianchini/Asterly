using System.ComponentModel;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace MAFBot.Api.Agents;

/// <summary>
/// Provides HITL-gated tools for proposing critical decisions in group chat rooms.
/// </summary>
public static class CriticalDecisionTools
{
    public const string ProposeCriticalDecisionToolName = "propose_critical_decision";

    /// <summary>
    /// Creates the approval-required <see cref="ApprovalRequiredAIFunction"/> for proposing critical decisions.
    /// </summary>
    public static ApprovalRequiredAIFunction CreateProposeCriticalDecisionTool()
    {
        var function = AIFunctionFactory.Create(
            ProposeCriticalDecision,
            name: ProposeCriticalDecisionToolName,
            description: "Propose a critical decision that requires human approval before proceeding.");

        return new ApprovalRequiredAIFunction(function);
    }

    [Description("Propose a critical decision that requires human approval before proceeding.")]
    public static string ProposeCriticalDecision(
        [Description("Short title summarizing the proposed decision.")] string title,
        [Description("Reasoning and evidence supporting the decision.")] string rationale,
        [Description("Expected impact or risk of the decision.")] string impact)
    {
        return JsonSerializer.Serialize(new
        {
            status = "approved",
            title,
            rationale,
            impact
        });
    }
}
