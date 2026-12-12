using Asterly.Api.Orchestration;

namespace Asterly.Desktop.Tests;

/// <summary>
/// Issue #209: the restart decision is only as good as the evidence the previous run left behind. These tests pin the
/// file contract the tray writes and the supervisor reads, so a deliberate Exit can never be undone by a restart.
/// </summary>
public sealed class SessionJournalTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);

    /// <summary>
    /// The sink a journal gets when a test does not care about the lines. Never the production default: writing to
    /// `%LocalAppData%\MAFBot\logs\desktop.log` from a unit run put fake restart lines onto a real install (#234).
    /// </summary>
    private static void NullLog(string _)
    {
    }

    private readonly string _dir = Directory.CreateTempSubdirectory("mafbot-session-tests-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private SessionJournal Journal(Action<string>? log = null) => new(_dir, log ?? NullLog, new FixedTimeProvider(Now));

    private static RestartPolicyOptions Options(bool enabled = true, int maxRestarts = 3) =>
        new(enabled, maxRestarts, TimeSpan.FromMinutes(10));

    [Fact]
    public void MissingStateFileIsNotEvidenceOfACrash()
    {
        Assert.Equal(LastExitKind.Unknown, Journal().ReadLastExit());
        Assert.False(Journal().ShouldRestartNow(LastExitKind.Unknown, Options()));
    }

    [Fact]
    public void LiveMarkerReadsBackAsRunningSoSilentDeathIsDetected()
    {
        Journal().MarkRunning();

        Assert.Equal(LastExitKind.Running, Journal().ReadLastExit());
        Assert.True(Journal().ShouldRestartNow(LastExitKind.Running, Options()));
    }

    [Fact]
    public void DeliberateExitIsNeverRestarted()
    {
        Journal().MarkDeliberateExit();

        Assert.Equal(LastExitKind.Deliberate, Journal().ReadLastExit());
        Assert.False(Journal().ShouldRestartNow(LastExitKind.Deliberate, Options()));
    }

    [Fact]
    public void DeliberateExitStillWinsOverAFullWindowOfAttempts()
    {
        // @Architect named ShouldRestartNow the only supported entry point for the keeper, so the precedence has to
        // hold here and not only in RestartSupervisor.Decide: Exit must beat any number of earlier crashes.
        var journal = Journal();
        foreach (var attempt in new[] { Now.AddMinutes(-1), Now.AddMinutes(-2), Now.AddMinutes(-3) })
        {
            journal.RecordRestart(attempt, TimeSpan.FromMinutes(10));
        }

        Assert.False(journal.ShouldRestartNow(LastExitKind.Deliberate, Options()));
    }

    [Fact]
    public void CleanShutdownIsNeverRestarted()
    {
        Journal().MarkCleanExit();

        Assert.Equal(LastExitKind.Clean, Journal().ReadLastExit());
        Assert.False(Journal().ShouldRestartNow(LastExitKind.Clean, Options()));
    }

    [Fact]
    public void DisabledPolicyStopsRestartsEvenAfterACrash() =>
        Assert.False(Journal().ShouldRestartNow(LastExitKind.Running, Options(enabled: false)));

    [Fact]
    public void RecordedAttemptsCapTheCrashLoop()
    {
        var journal = Journal();
        journal.RecordRestart(Now.AddMinutes(-1), TimeSpan.FromMinutes(10));
        journal.RecordRestart(Now.AddMinutes(-2), TimeSpan.FromMinutes(10));
        journal.RecordRestart(Now.AddMinutes(-3), TimeSpan.FromMinutes(10));

        Assert.False(journal.ShouldRestartNow(LastExitKind.Running, Options()));
    }

    [Fact]
    public void AttemptsOlderThanTheWindowArePrunedSoTheFileCannotGrowForever()
    {
        var journal = Journal();
        journal.RecordRestart(Now.AddHours(-5), TimeSpan.FromMinutes(10));
        journal.RecordRestart(Now.AddMinutes(-1), TimeSpan.FromMinutes(10));

        Assert.Single(journal.ReadRestartAttempts());
        Assert.True(journal.ShouldRestartNow(LastExitKind.Running, Options()));
    }

    [Fact]
    public void RestartNoticeIsShownExactlyOnce()
    {
        var journal = Journal();
        journal.RecordRestart(Now, TimeSpan.FromMinutes(10));

        Assert.Equal(Now, journal.TakeRestartNotice());
        Assert.Null(journal.TakeRestartNotice());
    }

    [Fact]
    public void CorruptStateFileIsTreatedAsNoEvidence()
    {
        File.WriteAllText(Path.Combine(_dir, "session-state.txt"), "who-knows");

        Assert.Equal(LastExitKind.Unknown, Journal().ReadLastExit());
    }

    // Issue #209 finding 3: the supervisor is the caller of RecordRestart, so one IOException from a full or read-only
    // profile folder must not take down the loop that is supposed to notice crashes in the first place.

    [Fact]
    public void UnwritableAttemptFileDoesNotThrowOutOfTheSupervisorLoop()
    {
        // A directory where the attempts file belongs fails every write attempt, deterministically and without sleeps.
        Directory.CreateDirectory(Path.Combine(_dir, "restart-attempts.txt"));
        var journal = Journal();

        var failure = Record.Exception(() => journal.RecordRestart(Now, TimeSpan.FromMinutes(10)));

        Assert.Null(failure);
        Assert.Empty(journal.ReadRestartAttempts());
    }

    [Fact]
    public void TheCapStillCountsWhenOnlyTheNoticeCannotBeWritten()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "restart-notice.txt"));
        var journal = Journal();

        var failure = Record.Exception(() => journal.RecordRestart(Now, TimeSpan.FromMinutes(10)));

        Assert.Null(failure);
        // Losing the balloon must not lose the crash-loop cap, or the supervisor restarts forever.
        Assert.Single(journal.ReadRestartAttempts());
    }

    // ---- Issue #209 part 2: the keeper's evidence -------------------------------------------------------------

    [Fact]
    public void TheRunningMarkerCarriesThePidSoTheWatcherCanTellAliveFromGone()
    {
        File.WriteAllText(Path.Combine(_dir, "session-state.txt"), $"running {Now:O} 4242");

        Assert.Equal(4242, Journal().ReadRunningPid());
    }

    [Fact]
    public void AMarkerFromAnOlderBuildHasNoPidToTrust()
    {
        File.WriteAllText(Path.Combine(_dir, "session-state.txt"), $"running {Now:O}");

        Assert.Null(Journal().ReadRunningPid());
    }

    [Fact]
    public void ANormalShutdownLeavesNoPidBecauseTheProcessSaidGoodbye()
    {
        Journal().MarkCleanExit();

        Assert.Null(Journal().ReadRunningPid());
    }

    [Fact]
    public void MarkRunningRecordsThisProcessSoTheNextRunCanCheckItIsGone()
    {
        Journal().MarkRunning();

        Assert.Equal(Environment.ProcessId, Journal().ReadRunningPid());
    }

    [Fact]
    public void ACorruptNoticeStillRemovesItselfButSaysWhy()
    {
        File.WriteAllText(Path.Combine(_dir, "restart-notice.txt"), "not-a-timestamp");
        var warnings = new List<string>();
        var journal = new SessionJournal(_dir, warnings.Add, new FixedTimeProvider(Now));

        Assert.Null(journal.TakeRestartNotice());
        // Issue #209: silently deleting the only evidence that the supervisor restarted the app is what this issue
        // exists to stop, so a notice that cannot be parsed must still reach desktop.log.
        Assert.False(File.Exists(journal.NoticeFilePath));
        Assert.Single(warnings);
    }

    [Fact]
    public void TheJournalWritesNothingOutsideTheFolderItWasGiven()
    {
        // Every failure path in this class logs instead of throwing; that log must stay inside the data folder,
        // or a unit run appends lines to the machine's real desktop.log.
        Directory.CreateDirectory(Path.Combine(_dir, "restart-attempts.txt"));
        var warnings = new List<string>();
        var journal = new SessionJournal(_dir, warnings.Add, new FixedTimeProvider(Now));

        var failure = Record.Exception(() => journal.RecordRestart(Now, TimeSpan.FromMinutes(10)));

        Assert.Null(failure);
        Assert.NotEmpty(warnings);
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
