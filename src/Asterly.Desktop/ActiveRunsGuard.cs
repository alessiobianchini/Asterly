namespace Asterly.Desktop;

/// <summary>
/// Issue 303: Exit and "install the update" stop the app at once and the host then cancels every active bot run, including
/// runs waiting on an approval. This builds the question asked first; the dialog itself stays in the tray. Pure, so the
/// wording and the "no runs, no prompt" rule are unit-testable without a WinForms message box.
/// </summary>
internal static class ActiveRunsGuard
{
    /// <summary>The confirmation text, or null when nothing is running and the action may proceed silently.</summary>
    internal static string? ConfirmationMessage(int activeRuns, string action)
    {
        if (activeRuns <= 0)
        {
            return null;
        }

        var runs = activeRuns == 1 ? "1 bot run is" : $"{activeRuns} bot runs are";
        return $"{runs} still active. {action} and cancel {(activeRuns == 1 ? "it" : "them")}?";
    }
}
