namespace Asterly.Api.Orchestration;

/// <summary>
/// Process-wide feed of the run events a user should hear about outside the chat stream: a new HITL approval request
/// and the end of a run. Hosts such as the desktop tray subscribe to it to show native notifications.
/// </summary>
public sealed class RunNotificationFeed
{
    public event Action<OrchestratorEvent>? Published;

    internal void Publish(OrchestratorEvent item)
    {
        if (item is not (ApprovalRequiredEvent or RunFinishedEvent) || Published is not { } handlers)
        {
            return;
        }

        foreach (var handler in handlers.GetInvocationList().Cast<Action<OrchestratorEvent>>())
        {
            try
            {
                handler(item);
            }
            catch
            {
                // A notification subscriber must never break the run that raised the event.
            }
        }
    }
}
