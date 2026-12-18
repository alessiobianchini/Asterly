namespace Asterly.Api.Orchestration;

/// <summary>
/// Process-wide feed of the run events a user should hear about outside the chat stream: approval requests, run
/// failures, NEEDS-USER replies and run completion. Hosts such as the desktop tray subscribe for notifications.
/// </summary>
public sealed class RunNotificationFeed
{
    public event Action<OrchestratorEvent>? Published;

    internal void Publish(OrchestratorEvent item)
    {
        var shouldPublish = item is ApprovalRequiredEvent or RunFinishedEvent or RunErrorEvent ||
                            item is BotMessageEndEvent botMessage &&
                            botMessage.Content.StartsWith("NEEDS-USER:", StringComparison.Ordinal);
        if (!shouldPublish || Published is not { } handlers)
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
