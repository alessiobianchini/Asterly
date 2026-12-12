using Microsoft.Extensions.AI;

namespace Asterly.Api.Orchestration;

/// <summary>
/// Per-run data-exfiltration guard (#109). Once a run calls any tool other than the outbound web tools
/// (file, terminal, SQL, MCP, ... all count: unknown tools fail closed), later outbound calls in the same
/// run need human approval, so private data cannot silently leave through a URL or query string.
/// The orchestrator starts a run with <see cref="BeginRun"/>; the value flows to tool invocations through
/// the async context.
/// </summary>
internal sealed class RunTaint
{
    private static readonly AsyncLocal<RunTaint?> CurrentRun = new();

    public static RunTaint? Current => CurrentRun.Value;

    public bool IsTainted => Source is not null;

    /// <summary>The first tool that read data in this run.</summary>
    public string? Source { get; private set; }

    public static RunTaint BeginRun() => CurrentRun.Value = new RunTaint();

    public static bool IsOutbound(string toolName) =>
        toolName.Trim().ToLowerInvariant() is "web_fetch" or "web_search";

    public void Mark(string toolName)
    {
        if (Source is null && !IsOutbound(toolName))
        {
            Source = toolName;
        }
    }
}

/// <summary>Requires approval for an outbound tool only while the current run is tainted.</summary>
internal sealed class TaintGatedAIFunction(AIFunction innerFunction) : DelegatingAIFunction(innerFunction)
{
    private readonly ApprovalRequiredAIFunction _approvalRequired = new(innerFunction);

    public override object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceType == typeof(ApprovalRequiredAIFunction) && RunTaint.Current?.IsTainted == true
            ? _approvalRequired
            : base.GetService(serviceType, serviceKey);
}
