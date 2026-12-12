namespace Asterly.Desktop.Tests;

/// <summary>
/// Issue 298: when Windows ends the session the tray is killed without running its shutdown path, so the marker stayed
/// "running" and the next sign-in looked like a crash. The recorder is the seam that writes the clean marker.
/// </summary>
public sealed class SessionEndRecorderTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("mafbot-session-end-tests-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void SessionEnding_WritesTheCleanMarkerAndLogsOnce()
    {
        var journal = new SessionJournal(_dir, _ => { });
        journal.MarkRunning();
        var lines = new List<string>();
        var recorder = new SessionEndRecorder(journal.MarkCleanExit, lines.Add);

        recorder.OnSessionEnding();
        recorder.OnSessionEnding();

        Assert.Equal(LastExitKind.Clean, journal.ReadLastExit());
        Assert.Single(lines);
        Assert.Contains("Session ending", lines[0]);
    }

    [Fact]
    public void SessionEnding_ASessionThatStillRunsIsAnUnrecordedCrash()
    {
        var journal = new SessionJournal(_dir, _ => { });
        journal.MarkRunning();

        Assert.NotEqual(LastExitKind.Clean, journal.ReadLastExit());
    }

    [Fact]
    public void SessionEnding_ARecordingFailureIsLoggedAndDoesNotThrow()
    {
        var lines = new List<string>();
        var recorder = new SessionEndRecorder(() => throw new IOException("disk"), lines.Add);

        recorder.OnSessionEnding();

        Assert.Contains(lines, l => l.Contains("IOException"));
    }
}
