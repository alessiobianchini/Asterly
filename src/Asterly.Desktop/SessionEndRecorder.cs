namespace Asterly.Desktop;

/// <summary>
/// Records a clean exit when Windows ends the session (logoff, restart, shutdown). The tray is terminated without its
/// own shutdown path running, so without this the marker stays "running" and the next sign-in is mistaken for a crash.
/// A seam (plain callbacks) so the marker write is unit-testable without raising a real session end (issue 298).
/// </summary>
internal sealed class SessionEndRecorder(Action markCleanExit, Action<string> log)
{
    private int _handled;

    public void OnSessionEnding()
    {
        // Windows can raise the event more than once while ending a session.
        if (Interlocked.Exchange(ref _handled, 1) == 1)
        {
            return;
        }

        log("Session ending (logoff, restart or shutdown): recording a clean exit.");
        try
        {
            markCleanExit();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log($"Could not record the session end: {ex.GetType().Name}");
        }
    }
}
