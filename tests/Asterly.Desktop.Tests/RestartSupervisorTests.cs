using Asterly.Api.Orchestration;

namespace Asterly.Desktop.Tests;

/// <summary>
/// Issue #209 part 2: the keeper that actually starts Asterly again. The decision is a pure function so the whole
/// matrix - crash, deliberate Exit, crash-loop cap, sliding window, healthy process - is checked without launching a
/// process or waiting for a timer. A live process must never be relaunched (the single-instance mutex would turn it
/// into a spurious browser window) and a deliberate Exit must beat any number of earlier crashes.
/// </summary>
public sealed class RestartSupervisorTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);

    /// <summary>
    /// Sink for tests that do not assert on the lines. Required because <see cref="SessionJournal"/> and
    /// <c>RestartSupervisor</c> no longer default to <c>Program.AppendLog</c>: a unit run that omitted a collector
    /// used to append fake restart lines to the machine's own desktop.log (#234, supervisor report of 19:35/19:38).
    /// </summary>
    private static void NullLog(string _)
    {
    }

    private readonly string _dir = Directory.CreateTempSubdirectory("mafbot-supervisor-tests-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private SessionJournal Journal(Action<string>? log = null) => new(_dir, log ?? NullLog, new FixedTimeProvider(Now));

    private static RestartPolicyOptions Options(bool enabled = true, int maxRestarts = 3) =>
        new(enabled, maxRestarts, TimeSpan.FromMinutes(10));

    /// <summary>Writes the state file the way a live tray leaves it: kind, timestamp, PID - and nothing after that.</summary>
    private void WriteRunningState(int pid = 4242) =>
        File.WriteAllText(Path.Combine(_dir, "session-state.txt"), $"running {Now:O} {pid}");

    private void WriteAttempts(params DateTimeOffset[] attempts) => File.WriteAllLines(
        Path.Combine(_dir, "restart-attempts.txt"),
        attempts.Select(a => a.ToString("O", System.Globalization.CultureInfo.InvariantCulture)));

    private DateTimeOffset[] InsideTheWindow() => [Now.AddMinutes(-1), Now.AddMinutes(-2), Now.AddMinutes(-3)];

    private DateTimeOffset[] SlidOutOfTheWindow() => [Now.AddMinutes(-11), Now.AddMinutes(-12), Now.AddMinutes(-13)];

    [Fact]
    public void UnexpectedExitOfADeadProcessIsRestarted()
    {
        Assert.Equal(SupervisorDecision.Restart,
            RestartSupervisor.Decide(Now, LastExitKind.Running, processAlive: false, [], Options()));
    }

    [Fact]
    public void ALiveProcessIsNeverRelaunched()
    {
        // The watcher runs beside a healthy app: starting a second instance only opens a browser and exits.
        Assert.Equal(SupervisorDecision.None,
            RestartSupervisor.Decide(Now, LastExitKind.Running, processAlive: true, [], Options()));
    }

    [Fact]
    public void DeliberateExitStaysDownEvenAfterThreeCrashes()
    {
        Assert.Equal(SupervisorDecision.None,
            RestartSupervisor.Decide(Now, LastExitKind.Deliberate, processAlive: false, InsideTheWindow(), Options()));
    }

    [Fact]
    public void CleanShutdownIsNeverRestarted()
    {
        Assert.Equal(SupervisorDecision.None,
            RestartSupervisor.Decide(Now, LastExitKind.Clean, processAlive: false, [], Options()));
    }

    [Fact]
    public void MissingEvidenceIsTreatedAsHealthyRatherThanCrashed()
    {
        Assert.Equal(SupervisorDecision.None,
            RestartSupervisor.Decide(Now, LastExitKind.Unknown, processAlive: false, [], Options()));
    }

    [Fact]
    public void TheCrashLoopCapStopsTheRestarts()
    {
        Assert.Equal(SupervisorDecision.GiveUp,
            RestartSupervisor.Decide(Now, LastExitKind.Running, processAlive: false, InsideTheWindow(), Options()));
    }

    [Fact]
    public void TheCapResumesOnceTheOldAttemptsSlideOutOfTheWindow()
    {
        // Sliding, not cumulative: a problem that recurs every hour keeps being retried instead of abandoned.
        Assert.Equal(SupervisorDecision.Restart,
            RestartSupervisor.Decide(Now, LastExitKind.Running, processAlive: false, SlidOutOfTheWindow(), Options()));
    }

    [Fact]
    public void DisabledPolicyRestartsNothing()
    {
        Assert.Equal(SupervisorDecision.None,
            RestartSupervisor.Decide(Now, LastExitKind.Running, processAlive: false, [], Options(enabled: false)));
    }

    [Fact]
    public void ZeroMaxRestartsDisablesRestartingWithoutWarningAboutIt()
    {
        Assert.Equal(SupervisorDecision.None,
            RestartSupervisor.Decide(Now, LastExitKind.Running, processAlive: false, InsideTheWindow(), Options(maxRestarts: 0)));
    }

    [Fact]
    public void FutureAttemptStampsCannotLockTheWatcherOut()
    {
        // A clock change or another instance writing the same file must not be counted as attempts already made.
        var future = new[] { Now.AddMinutes(30), Now.AddMinutes(30), Now.AddMinutes(30) };

        Assert.Equal(SupervisorDecision.Restart,
            RestartSupervisor.Decide(Now, LastExitKind.Running, processAlive: false, future, Options()));
    }

    // ---- the tick: what the loop does with that evidence ------------------------------------------------------

    [Fact]
    public void ACrashedRunIsStartedAgainAndRecordedOnce()
    {
        WriteRunningState();
        var journal = Journal();
        var started = new List<string>();
        var supervisor = NewSupervisor(journal, started, _ => false);

        supervisor.Tick();

        Assert.Equal([@"C:\app\Asterly.exe"], started);
        Assert.Single(journal.ReadRestartAttempts());
    }

    [Fact]
    public void ARestartLeavesTheNoticeTheReplacedTrayShowsOnce()
    {
        WriteRunningState();
        var journal = Journal();
        var supervisor = NewSupervisor(journal, new List<string>(), _ => false);

        supervisor.Tick();

        Assert.Equal(Now, journal.TakeRestartNotice());
    }

    [Fact]
    public void AHealthyRunStartsNothingAndRecordsNothing()
    {
        WriteRunningState();
        var journal = Journal();
        var started = new List<string>();
        var supervisor = NewSupervisor(journal, started, _ => true);

        supervisor.Tick();

        Assert.Empty(started);
        Assert.Empty(journal.ReadRestartAttempts());
    }

    [Fact]
    public void AStateFileWithoutAPidIsNotEvidenceOfACrash()
    {
        // Written by a pre-#209 build: guessing "dead" here would restart over a live tray.
        File.WriteAllText(Path.Combine(_dir, "session-state.txt"), $"running {Now:O}");
        var started = new List<string>();
        var supervisor = NewSupervisor(Journal(), started, _ => false);

        supervisor.Tick();

        Assert.Empty(started);
    }

    [Fact]
    public void TheRecordedPidIsWhatTheLivenessCheckAsksAbout()
    {
        WriteRunningState(pid: 4242);
        var seen = new List<int>();
        var supervisor = new RestartSupervisor(Journal(), Options(), @"C:\app\Asterly.exe",
            timeProvider: new FixedTimeProvider(Now), isAlive: pid => { seen.Add(pid); return true; }, log: NullLog);

        supervisor.Tick();

        Assert.Equal([4242], seen);
    }

    [Fact]
    public void TheWatcherNeverRewritesTheStateFileItDependsOn()
    {
        // MarkRunning() belongs to the tray; if the keeper wrote it, the crash evidence would erase itself.
        WriteRunningState();
        var journal = Journal();
        var before = File.ReadAllText(journal.StateFilePath);
        var supervisor = NewSupervisor(journal, new List<string>(), _ => false);

        supervisor.Tick();

        Assert.Equal(before, File.ReadAllText(journal.StateFilePath));
    }

    [Fact]
    public void GivingUpIsWarnedAboutOnceRatherThanEveryMinute()
    {
        WriteRunningState();
        var journal = Journal();
        foreach (var attempt in InsideTheWindow())
        {
            journal.RecordRestart(attempt, TimeSpan.FromMinutes(10));
        }

        var lines = new List<string>();
        var supervisor = new RestartSupervisor(journal, Options(), @"C:\app\Asterly.exe",
            timeProvider: new FixedTimeProvider(Now), isAlive: _ => false, log: lines.Add);

        supervisor.Tick();
        supervisor.Tick();
        supervisor.Tick();

        // The scheduled task starts a fresh process every minute, so "once" has to survive process death: without a
        // file marker this would add a line to desktop.log 1440 times a day, forever.
        Assert.Single(lines, l => l.Contains(RestartSupervisor.GiveUpPhrase, StringComparison.Ordinal));
    }

    [Fact]
    public void AWarningIsIssuedAgainAfterTheLoopRestartsSomething()
    {
        WriteRunningState();
        var journal = Journal();
        var lines = new List<string>();
        var supervisor = new RestartSupervisor(journal, Options(), @"C:\app\Asterly.exe",
            timeProvider: new FixedTimeProvider(Now), isAlive: _ => false, log: lines.Add);

        WriteAttempts(InsideTheWindow());
        supervisor.Tick();                       // cap reached -> warn
        WriteAttempts(SlidOutOfTheWindow());
        supervisor.Tick();                       // window slid -> restart, which re-arms the warning
        WriteAttempts(InsideTheWindow());
        supervisor.Tick();                       // cap reached again -> warn again

        Assert.Equal(2, lines.Count(l => l.Contains(RestartSupervisor.GiveUpPhrase, StringComparison.Ordinal)));
    }

    [Fact]
    public void EachRestartIsLoggedSoTheGapInBotsIsExplainableAfterwards()
    {
        WriteRunningState();
        var journal = Journal();
        var lines = new List<string>();
        // startProcess is injected on purpose: a test that left it out would run Process.Start on a path that does
        // not exist and log "Could not start Asterly" as a second line, which is what this assertion counts.
        var supervisor = new RestartSupervisor(journal, Options(), @"C:\app\Asterly.exe",
            timeProvider: new FixedTimeProvider(Now), isAlive: _ => false,
            startProcess: _ => { }, log: lines.Add);

        supervisor.Tick();

        Assert.Single(lines, l => l.Contains("restart", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void TheCapStillHoldsWhenTheAttemptLogFileCannotBeWritten()
    {
        // RecordRestart swallows IO errors on purpose (finding 3: one read-only folder must not kill the loop), but
        // that means the evidence the cap counts is exactly the thing that can go missing. If a failed write is
        // ignored, every tick sees zero attempts and a wedged install gets a fresh tray every minute forever, which is
        // the silent spin #209 exists to stop.
        Directory.CreateDirectory(Path.Combine(_dir, "restart-attempts.txt"));
        WriteRunningState();
        var journal = new SessionJournal(_dir, NullLog, new FixedTimeProvider(Now));
        var started = new List<string>();
        var supervisor = new RestartSupervisor(journal, Options(), @"C:\app\Asterly.exe",
            timeProvider: new FixedTimeProvider(Now), isAlive: _ => false, startProcess: started.Add, log: _ => { });

        for (var tick = 0; tick < 6; tick++)
        {
            supervisor.Tick();
        }

        Assert.True(started.Count <= Options().MaxRestarts,
            $"started the app {started.Count} times with MaxRestarts={Options().MaxRestarts}: the cap silently stopped counting");
    }

    [Fact]
    public void RefusingToRestartBecauseTheLogIsUnwritableSaysWhy()
    {
        // Fail closed is only half a fix: a wedged install that stops restarting must explain itself, or the user sees
        // an app that never comes back and no record of why. The count assertion above cannot catch a silent version.
        Directory.CreateDirectory(Path.Combine(_dir, "restart-attempts.txt"));
        WriteRunningState();
        var journal = new SessionJournal(_dir, NullLog, new FixedTimeProvider(Now));
        var lines = new List<string>();
        var supervisor = new RestartSupervisor(journal, Options(), @"C:\app\Asterly.exe",
            timeProvider: new FixedTimeProvider(Now), isAlive: _ => false,
            startProcess: _ => { }, log: lines.Add);

        supervisor.Tick();

        Assert.DoesNotContain(lines, l => l.Contains("starting", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(lines, l => l.Contains("restart-attempts.txt", StringComparison.Ordinal)
                                   && l.Contains("not writable", StringComparison.OrdinalIgnoreCase));
    }

    // ---- #234: the settings must reach the persistence, not only the decision ---------------------------------------

    [Fact]
    public void ADisabledPolicyStartsNothingEvenOnATickThatSeesACrashedRun()
    {
        // Decide already returns None when switched off; this pins the same thing one level up, because the acceptance
        // criterion is "a --watch run must not keep launching", and the loop is what does the launching.
        WriteRunningState();
        var started = new List<string>();
        var supervisor = new RestartSupervisor(Journal(), Options(enabled: false), @"C:\app\Asterly.exe",
            timeProvider: new FixedTimeProvider(Now), isAlive: _ => false, startProcess: started.Add, log: _ => { });

        supervisor.Tick();

        Assert.Empty(started);
    }

    [Theory]
    [InlineData(@"{""Resilience"":{""AutoRestart"":{""Enabled"":false}}}", false)]
    [InlineData(@"{""Resilience"":{""AutoRestart"":{""MaxRestarts"":0}}}", false)]
    [InlineData(@"{""Resilience"":{""AutoRestart"":{""Enabled"":true,""MaxRestarts"":3}}}", true)]
    public void WhateverTheSettingsSayIsWhatBothHalvesOfTheFeatureObey(string json, bool expected)
    {
        // The whole bug in one assertion: the tick and the task registration must read the same flag. A machine where
        // Decide honours the setting while the startup repair re-registers the task is a user who opted out of a
        // persistence entry they cannot see.
        File.WriteAllText(Path.Combine(_dir, "appsettings.user.json"), json);

        Assert.Equal(expected, RestartSupervisor.WillRestartAnything(RestartSupervisor.ReadOptions(_dir, NullLog)));
    }

    [Fact]
    public void SettingsThatCannotBeParsedStillRestartRatherThanLeavingTheAppDown()
    {
        // Documented fail-open on the *decision* side: staying down is the bug #209 is about. Pinned so the #234 fix
        // cannot quietly invert it into "unreadable settings means remove the watchdog".
        File.WriteAllText(Path.Combine(_dir, "appsettings.user.json"), "{ not json");
        var lines = new List<string>();

        var options = RestartSupervisor.ReadOptions(_dir, lines.Add);

        Assert.True(RestartSupervisor.WillRestartAnything(options));
    }

    // ---- #1041: an installer that is still writing must not be raced by the keeper -------------------------------

    [Fact]
    public void WhileSetupRunsTheTurnIsSkippedAndSaysWhy()
    {
        WriteRunningState();
        var journal = Journal();
        var started = new List<string>();
        var lines = new List<string>();
        var supervisor = SupervisorWithSetup(journal, started, lines.Add, setupIsRunning: () => true);

        supervisor.Tick();

        Assert.Empty(started);
        Assert.Contains(lines, l => l.Contains(RestartSupervisor.SetupSkipPhrase, StringComparison.Ordinal));
    }

    [Fact]
    public void SkippingTurnsForSetupDoesNotBurnTheRestartCap()
    {
        // The point of checking before the decision rather than inside it: a ten-minute install spans ten ticks, and
        // ticks that consumed an attempt would let the cap decide "give up" over an installer that never crashed.
        WriteRunningState();
        var journal = Journal();
        var started = new List<string>();
        var supervisor = SupervisorWithSetup(journal, started, _ => { }, setupIsRunning: () => true);

        for (var tick = 0; tick < 6; tick++)
        {
            supervisor.Tick();
        }

        Assert.Empty(started);
        Assert.Empty(journal.ReadRestartAttempts());
    }

    [Fact]
    public void TheRunAfterSetupFinishesRestartsAsUsual()
    {
        WriteRunningState();
        var journal = Journal();
        var started = new List<string>();
        var held = true;
        var supervisor = SupervisorWithSetup(journal, started, _ => { }, setupIsRunning: () => held);

        supervisor.Tick();
        Assert.Empty(started);

        held = false;
        supervisor.Tick();

        Assert.Equal([@"C:\app\Asterly.exe"], started);
        Assert.Single(journal.ReadRestartAttempts());
    }

    [Fact]
    public void WithNoInstallerRunningTheSkipAddsNothingToTheLog()
    {
        WriteRunningState();
        var started = new List<string>();
        var lines = new List<string>();
        var supervisor = SupervisorWithSetup(Journal(), started, lines.Add, setupIsRunning: () => false);

        supervisor.Tick();

        Assert.Single(started);
        Assert.DoesNotContain(lines, l => l.Contains(RestartSupervisor.SetupSkipPhrase, StringComparison.Ordinal));
    }

    [Fact]
    public void TheInstallerPublishesTheMutexNamesTheWatchdogChecks()
    {
        // Two halves of one contract in two languages. A drifted name on either side would leave the fix inert with
        // every test green, so both namespaces the guard probes are asserted against the script that hands them to
        // Windows: the session one a double-click install lands in, the global one a deployment tool running as SYSTEM.
        var scriptPath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "..", "installer", "Asterly.iss"));
        var script = File.ReadAllText(scriptPath);

        Assert.Contains(
            "SetupMutex=" + Program.SetupMutexName + "," + Program.GlobalSetupMutexName,
            script,
            StringComparison.Ordinal);
    }

    private RestartSupervisor SupervisorWithSetup(
        SessionJournal journal,
        List<string> started,
        Action<string> log,
        Func<bool> setupIsRunning) =>
        new(journal, Options(), @"C:\app\Asterly.exe", log,
            timeProvider: new FixedTimeProvider(Now), isAlive: _ => false, startProcess: started.Add,
            setupIsRunning: setupIsRunning);

    private RestartSupervisor NewSupervisor(SessionJournal journal, List<string> started, Func<int, bool> isAlive) =>
        new(journal, Options(), @"C:\app\Asterly.exe", NullLog,
            timeProvider: new FixedTimeProvider(Now), isAlive: isAlive, startProcess: started.Add,
            setupIsRunning: () => false);

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
