using System.Diagnostics.Metrics;

namespace Asterly.Api.Orchestration;

/// <summary>
/// Minimal run metrics on the "Asterly" meter (exported by the OpenTelemetry setup in ServiceDefaults).
/// </summary>
public sealed class AsterlyMetrics
{
    public const string MeterName = "Asterly";

    private readonly Counter<long> _runsStarted;
    private readonly Counter<long> _runsFinished;
    private readonly Counter<long> _turnsCompleted;
    private readonly Counter<long> _errors;
    private readonly Histogram<double> _runDuration;
    private readonly Counter<long> _tokens;
    private readonly Counter<long> _toolCalls;
    private readonly Counter<long> _approvals;
    private readonly Histogram<long> _approvalRequestsPerRun;
    private readonly Counter<long> _llmAttempts;
    private readonly Counter<long> _llmRetries;
    private readonly Counter<long> _llmTimeouts;

    public AsterlyMetrics(IMeterFactory meterFactory)
    {
        var meter = meterFactory.Create(MeterName);
        _runsStarted = meter.CreateCounter<long>("asterly.runs.started", description: "Runs started.");
        _runsFinished = meter.CreateCounter<long>("asterly.runs.finished", description: "Runs finished, by outcome.");
        _turnsCompleted = meter.CreateCounter<long>("asterly.turns.completed", description: "Bot turns completed.");
        _errors = meter.CreateCounter<long>("asterly.errors", description: "Orchestration runs that failed.");
        _runDuration = meter.CreateHistogram<double>("asterly.run.duration", unit: "s", description: "Run duration.");
        _tokens = meter.CreateCounter<long>("asterly.llm.tokens", description: "LLM tokens used, by source (provider or estimated).");
        _toolCalls = meter.CreateCounter<long>("asterly.tool.calls", description: "Tool calls, by status.");
        _approvals = meter.CreateCounter<long>("asterly.approvals", description: "Approval decisions, by outcome.");
        _approvalRequestsPerRun = meter.CreateHistogram<long>(
            "asterly.run.approval_requests",
            unit: "{request}",
            description: "Human approval prompts requested per run, by mode.");
        _llmAttempts = meter.CreateCounter<long>("asterly.llm.attempts", description: "LLM streaming calls started (including retries).");
        _llmRetries = meter.CreateCounter<long>("asterly.llm.retries", description: "LLM calls retried, by reason.");
        _llmTimeouts = meter.CreateCounter<long>("asterly.llm.timeouts", description: "LLM calls that timed out.");
    }

    public void RunStarted() => _runsStarted.Add(1);

    public void TurnCompleted() => _turnsCompleted.Add(1);

    public void Error() => _errors.Add(1);

    public void RunFinished(string outcome, TimeSpan duration)
    {
        _runsFinished.Add(1, new KeyValuePair<string, object?>("outcome", outcome));
        _runDuration.Record(duration.TotalSeconds, new KeyValuePair<string, object?>("outcome", outcome));
    }

    public void Tokens(long tokens, bool estimated) =>
        _tokens.Add(tokens, new KeyValuePair<string, object?>("source", estimated ? "estimated" : "provider"));

    public void ToolCall(string status) => _toolCalls.Add(1, new KeyValuePair<string, object?>("status", status));

    public void Approval(string outcome) => _approvals.Add(1, new KeyValuePair<string, object?>("outcome", outcome));

    public void ApprovalRequestsPerRun(long requests, string mode) =>
        _approvalRequestsPerRun.Record(requests, new KeyValuePair<string, object?>("mode", mode));

    public void LlmAttempt() => _llmAttempts.Add(1);

    public void LlmRetry(string reason) => _llmRetries.Add(1, new KeyValuePair<string, object?>("reason", reason));

    public void LlmTimeout() => _llmTimeouts.Add(1);
}
