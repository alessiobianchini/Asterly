namespace Asterly.Desktop.Tests;

/// <summary>
/// Issue #239: desktop.log was a bare append with no bound, and it became load-bearing the moment the watchdog started
/// writing a registration line into it on every launch - that file is how support proves whether the scheduled task
/// exists, so a log that grows forever is a log that eventually stops being useful.
/// The cap logic takes the path as a parameter on purpose: every case here runs against a temporary folder, and none of
/// them may touch `%LocalAppData%\MAFBot\logs\desktop.log`, which is the lesson #234 learned the hard way.
/// </summary>
public sealed class DesktopLogTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("mafbot-log-tests-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string LogPath => Path.Combine(_dir, "desktop.log");

    private string ArchivedPath => LogPath + ".1";

    private string ReadLog() => File.ReadAllText(LogPath);

    [Fact]
    public void TheDocumentedLimitIsOneMebibyte()
    {
        // The number is part of the contract (#239): no single log file grows past this, and one generation of history
        // is kept next to it, so the documented worst case on disk is twice this.
        Assert.Equal(1024 * 1024, Program.MaxLogBytes);
    }

    [Fact]
    public void ALineIsAppendedToAFreshFile()
    {
        Program.AppendToLog(LogPath, "first");

        Assert.Contains("first", ReadLog());
        Assert.False(File.Exists(ArchivedPath), "a log under the limit must not be rolled");
    }

    [Fact]
    public void RepeatedLinesAllStayInOrderBelowTheLimit()
    {
        Program.AppendToLog(LogPath, "one", maxBytes: 4096);
        Program.AppendToLog(LogPath, "two", maxBytes: 4096);

        var text = ReadLog();
        Assert.True(text.IndexOf("one", StringComparison.Ordinal) < text.IndexOf("two", StringComparison.Ordinal),
            "appending must not reorder history");
        Assert.False(File.Exists(ArchivedPath));
    }

    [Fact]
    public void AFileExactlyAtTheLimitIsStillTheCurrentOne()
    {
        // Boundary the other way from the roll: rolling the moment a file happens to land on the cap would throw away
        // the whole previous generation for one byte.
        var seed = new string('x', 64) + Environment.NewLine;
        File.WriteAllText(LogPath, seed);

        Program.AppendToLog(LogPath, "before", maxBytes: seed.Length);

        Assert.False(File.Exists(ArchivedPath), "exactly at the limit is not over it");
        Assert.Contains("before", ReadLog());
    }

    [Fact]
    public void AnOverLimitFileIsRolledAsideBeforeTheNewLineIsWritten()
    {
        File.WriteAllText(LogPath, new string('x', 4096) + Environment.NewLine);

        Program.AppendToLog(LogPath, "Watchdog task registered", maxBytes: 1024);

        Assert.DoesNotContain(new string('x', 4096), ReadLog());
        Assert.Contains("Watchdog task registered", ReadLog());
    }

    [Fact]
    public void RollingKeepsThePreviousGenerationReachableInsteadOfDestroyingIt()
    {
        // #239 allows truncate-or-roll; roll is the one that preserves the diagnosis. A crash the night before is
        // still in this folder, one file over, rather than truncated away to make room.
        File.WriteAllText(LogPath, "the reason the app died" + Environment.NewLine + new string('y', 4096));

        Program.AppendToLog(LogPath, "fresh launch", maxBytes: 1024);

        Assert.Contains("the reason the app died", File.ReadAllText(ArchivedPath));
        Assert.Contains("fresh launch", ReadLog());
    }

    [Fact]
    public void TheSecondRollReplacesTheFirstArchiveRatherThanFillingTheFolder()
    {
        // If the rename failed instead of overwriting, every roll after the second would fail and the log would grow
        // past its limit from then on - exactly the bug this issue exists to close.
        File.WriteAllText(LogPath, new string('a', 4096));
        Program.AppendToLog(LogPath, "first roll", maxBytes: 1024);
        File.AppendAllText(LogPath, new string('b', 4096));

        Program.AppendToLog(LogPath, "second roll", maxBytes: 1024);

        Assert.Contains("first roll", File.ReadAllText(ArchivedPath));
        Assert.Equal(new[] { "desktop.log", "desktop.log.1" },
            Directory.GetFiles(_dir).Select(f => Path.GetFileName(f)!).OrderBy(n => n, StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public void TheLineStillLandsWhenTheRollCannotRun()
    {
        // The archive name is taken by a directory, so the rename is guaranteed to fail. Losing the registration line
        // because housekeeping failed would be worse than a file one line over the cap.
        File.WriteAllText(LogPath, new string('c', 4096));
        Directory.CreateDirectory(ArchivedPath);

        Program.AppendToLog(LogPath, "Watchdog task registered", maxBytes: 1024);

        Assert.Contains("Watchdog task registered", ReadLog());
    }

    [Fact]
    public void AFailingWriteNeverThrowsOutOfALogCall()
    {
        // Callers are the crash handlers of a dying process; a logger that throws replaces the exception it recorded.
        // Here the parent "folder" is a file, so even CreateDirectory cannot succeed.
        var blocked = Path.Combine(_dir, "not-a-folder");
        File.WriteAllText(blocked, "occupied");

        var exception = Record.Exception(() =>
            Program.AppendToLog(Path.Combine(blocked, "logs", "desktop.log"), "unreachable", maxBytes: 1024));

        Assert.Null(exception);
    }

    [Fact]
    public void ALogLineLongerThanTheLimitDoesNotRollForever()
    {
        // A single unhandled-exception dump can be bigger than the cap. Rolling it away is fine, but the file left
        // behind must be back under the limit, or every later call rolls again.
        File.WriteAllText(LogPath, new string('d', 2048));

        Program.AppendToLog(LogPath, "short", maxBytes: 1024);

        Assert.True(new FileInfo(LogPath).Length <= 1024 + 256,
            "the file left after a roll must be back under the limit");
    }

    [Fact]
    public void AnErrorWithItsStackGoesThroughTheCappedWriter()
    {
        // Issue 301: LogError used a bare AppendAllText, so repeated failures could grow the file past 2 MiB.
        Program.AppendToLog(LogPath, new string('x', 200), maxBytes: 100);

        Program.AppendError(LogPath, "Background update check failed", new InvalidOperationException("boom"), maxBytes: 100);

        Assert.True(File.Exists(ArchivedPath), "an over-limit file must be rolled before the error is written");
        Assert.Contains("Background update check failed: System.InvalidOperationException: boom", ReadLog());
    }

    [Fact]
    public void AUiThreadExceptionProducesExactlyOneEntry()
    {
        var lines = new List<string>();

        Program.LogUiThreadException(new InvalidOperationException("ui boom"), lines.Add);

        var line = Assert.Single(lines);
        Assert.Contains("UI thread", line, StringComparison.Ordinal);
        Assert.Contains("ui boom", line, StringComparison.Ordinal);
    }
}
