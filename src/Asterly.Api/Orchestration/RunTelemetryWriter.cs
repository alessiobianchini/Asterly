using System.Diagnostics;
using System.Threading.Channels;
using Asterly.Api.Plugins;

namespace Asterly.Api.Orchestration;

/// <summary>
/// Wraps the run's event channel: every event that is written updates the metrics, and the run's end
/// (finished, limit reached, cancelled or failed) is logged once with its RunId, outcome and duration.
/// Approval requests and the run's end are also published to the <see cref="RunNotificationFeed"/>.
/// Observing the writer covers runs whose HTTP client has disconnected, too.
/// </summary>
public sealed class RunTelemetryWriter(
    ChannelWriter<OrchestratorEvent> inner,
    AsterlyMetrics? metrics,
    ILogger logger,
    Guid runId,
    RunNotificationFeed? notifications = null,
    LiveTurnTracker? liveTurns = null) : ChannelWriter<OrchestratorEvent>
{
    private readonly Stopwatch _elapsed = Stopwatch.StartNew();
    private bool _ended;

    public override bool TryWrite(OrchestratorEvent item)
    {
        if (!inner.TryWrite(item))
        {
            return false;
        }

        Observe(item);
        liveTurns?.Observe(item);
        notifications?.Publish(item);
        return true;
    }

    public override ValueTask<bool> WaitToWriteAsync(CancellationToken cancellationToken = default) =>
        inner.WaitToWriteAsync(cancellationToken);

    public override bool TryComplete(Exception? error = null) => inner.TryComplete(error);

    private void Observe(OrchestratorEvent item)
    {
        switch (item)
        {
            case RunStartedEvent:
                metrics?.RunStarted();
                logger.LogInformation("Run {RunId} started in room {RoomId}.", runId, item.RoomId);
                break;
            case BotMessageEndEvent:
                metrics?.TurnCompleted();
                break;
            case ToolCallEndEvent tool:
                metrics?.ToolCall(tool.Status);
                break;
            case OrchestratorStatusEvent { Status: "approval_expired" }:
                metrics?.Approval("expired");
                break;
            case RunFinishedEvent finished:
                var outcome = finished.LimitReached ? "limit_reached"
                    : finished.Reason == "Cancelled" ? "cancelled"
                    : "completed";
                End(outcome);
                logger.LogInformation(
                    "Run {RunId} finished: {Outcome} ({Reason}) after {Turns} turn(s) in {DurationMs} ms.",
                    runId, outcome, finished.Reason, finished.TurnsCompleted, _elapsed.ElapsedMilliseconds);
                break;
            case RunErrorEvent error:
                End("error");
                metrics?.Error();
                logger.LogError(
                    "Run {RunId} failed after {DurationMs} ms: {Error}",
                    runId, _elapsed.ElapsedMilliseconds, SecretRedactor.Redact(error.Error));
                break;
        }
    }

    private void End(string outcome)
    {
        if (_ended)
        {
            return;
        }

        _ended = true;
        metrics?.RunFinished(outcome, _elapsed.Elapsed);
    }
}
