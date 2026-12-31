namespace Asterly.Desktop.Tests;

/// <summary>
/// Issue #209 part 2: the scheduled task is the only new persistence this product adds, so its command line is built
/// from fixed pieces only. These tests pin the pure builders and the refusal path - the success path really calls
/// schtasks.exe and is covered by hand, never from a unit test.
/// </summary>
public sealed class WatchdogTaskTests
{
    private const string Exe = @"C:\Users\test\AppData\Local\Programs\Asterly\Asterly.exe";

    /// <summary>
    /// Sink for the cases that do not assert on the lines. Required rather than defaulted (#234): <c>KeepRegistered</c>
    /// logs what it decides about the task, and a test that let that reach <c>Program.AppendLog</c> would write into the
    /// desktop.log of the machine running the suite.
    /// </summary>
    private static void NullLog(string _)
    {
    }

    [Fact]
    public void TheTaskNameIsFixedBecauseTheUninstallerHasToAgreeOnIt()
    {
        // The uninstall script deletes this task by name; a renamed constant with an unchanged script silently leaves
        // a task pointing at a deleted exe, which then fails every minute forever.
        Assert.Equal("AsterlyWatchdog", WatchdogTask.TaskName);
        Assert.Contains(WatchdogTask.TaskName, WatchdogTask.BuildUnregisterArguments());
        Assert.Contains(WatchdogTask.TaskName, WatchdogTask.BuildRegisterArguments(@"C:	emp	ask.xml"));
    }

    private static readonly DateTime Boundary = new(2026, 12, 9, 15, 8, 0);

    [Fact]
    public void TheTaskRunsOnBatteryBothWhenStartingAndWhenTheChargerIsPulled()
    {
        // Issue 300: schtasks' defaults skip the watcher on battery, so auto-restart did nothing on an unplugged laptop.
        var xml = WatchdogTask.BuildTaskXml(Exe, Boundary);

        Assert.Contains("<DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>", xml, StringComparison.Ordinal);
        Assert.Contains("<StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>", xml, StringComparison.Ordinal);
    }

    [Fact]
    public void TheActionIsTheExecutablePlusALiteralFlagAndNothingElse()
    {
        var xml = WatchdogTask.BuildTaskXml(Exe, Boundary);

        Assert.Contains($"<Command>{Exe}</Command>", xml, StringComparison.Ordinal);
        Assert.Contains("<Arguments>--watch</Arguments>", xml, StringComparison.Ordinal);
        Assert.Equal(1, xml.Split("<Exec>").Length - 1);
    }

    [Fact]
    public void TheActionCarriesNoConfigurationContent()
    {
        // Acceptance criterion from #209: no path from user input, chat content, settings or the database reaches the
        // task action. The only inputs are the exe path and the literal flag, so assert exactly that.
        var xml = WatchdogTask.BuildTaskXml(Exe, Boundary);

        Assert.False(xml.Contains("--dataDir", StringComparison.Ordinal));
        Assert.False(xml.Contains("Resilience", StringComparison.Ordinal));
        Assert.Equal(1, xml.Split("--watch").Length - 1);
    }

    [Fact]
    public void ThePathIsXmlEscapedSoItCannotInjectElements()
    {
        var xml = WatchdogTask.BuildTaskXml(@"C:\R&D <x>\Asterly.exe", Boundary);

        Assert.Contains(@"<Command>C:\R&amp;D &lt;x&gt;\Asterly.exe</Command>", xml, StringComparison.Ordinal);
        Assert.DoesNotContain("<x>", xml, StringComparison.Ordinal);
    }

    [Fact]
    public void TheTaskRepeatsEveryMinuteFromTheStartBoundaryAndIsWellFormedXml()
    {
        var xml = WatchdogTask.BuildTaskXml(Exe, Boundary);

        Assert.Contains("<StartBoundary>2026-12-09T15:08:00</StartBoundary>", xml, StringComparison.Ordinal);
        Assert.Contains($"<Interval>PT{WatchdogTask.IntervalMinutes}M</Interval>", xml, StringComparison.Ordinal);
        Assert.Contains("<MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>", xml, StringComparison.Ordinal);
        System.Xml.Linq.XDocument.Parse(xml);
    }

    [Fact]
    public void RegisterArgumentsPointSchtasksAtTheXmlAndForceOverwrite()
    {
        var arguments = WatchdogTask.BuildRegisterArguments(@"C:	emp	ask.xml");

        Assert.Equal("/create", arguments[0]);
        Assert.Equal(WatchdogTask.TaskName, ValueAfter(arguments, "/tn"));
        Assert.Equal(@"C:	emp	ask.xml", ValueAfter(arguments, "/xml"));
        Assert.DoesNotContain("/tr", arguments);
        // /f is what makes a re-register idempotent instead of failing on the second launch.
        Assert.Contains("/f", arguments);
    }

    [Fact]
    public void RegisterWritesTheDefinitionBeforeCallingSchtasksAndRemovesItAfterwards()
    {
        string? seenPath = null;
        string? seenXml = null;

        Assert.True(WatchdogTask.Register(Exe, NullLog, run: args =>
        {
            seenPath = ValueAfter(args, "/xml");
            seenXml = File.ReadAllText(seenPath);
            return (0, "SUCCESS");
        }));

        Assert.Contains("<DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>", seenXml, StringComparison.Ordinal);
        Assert.False(File.Exists(seenPath));
    }

    [Fact]
    public void UnregisterArgumentsDeleteTheTaskAndDoNotFailOnAMissingOne()
    {
        Assert.Equal(["/delete", "/tn", WatchdogTask.TaskName, "/f"], WatchdogTask.BuildUnregisterArguments());
    }

    [Theory]
    [InlineData(Exe, true)]
    [InlineData(@"C:\Program Files\Asterly\Asterly.exe", true)]           // spaces are fine, quoting handles them
    [InlineData(@"C:\a""b\Asterly.exe", false)]                           // would close schtasks' own quote
    [InlineData("C:\\new\rline.exe", false)]                             // a split command line
    [InlineData("C:\\ta\tb.exe", false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    public void OnlyAPathThatCannotBreakOutOfTheQuotingIsAccepted(string path, bool expected)
    {
        Assert.Equal(expected, WatchdogTask.IsSafeExecutablePath(path));
    }

    [Fact]
    public void ANullPathIsRefused()
    {
        Assert.False(WatchdogTask.IsSafeExecutablePath(null));
    }

    // ---- the refusal path is the only one a test may enter: reaching Run() would spawn schtasks.exe -------------

    [Fact]
    public void AQuoteInTheInstallPathIsRefusedBeforeAnythingRuns()
    {
        var lines = new List<string>();

        Assert.False(WatchdogTask.Register(@"C:\evil""path\Asterly.exe", lines.Add));

        // "no watchdog" must be a visible outcome, and the log line must not echo the command it refused to build.
        Assert.Single(lines);
        Assert.Contains("not a safe task action", lines[0], StringComparison.Ordinal);
        Assert.DoesNotContain(@"C:\evil""path", lines[0], StringComparison.Ordinal);
    }

    [Fact]
    public void AMissingExecutablePathIsRefusedWithoutThrowing()
    {
        var lines = new List<string>();

        var failure = Record.Exception(() => Assert.False(WatchdogTask.Register(null, lines.Add)));

        Assert.Null(failure);
        Assert.Single(lines);
    }

    // ---- #234: the settings have to govern the task, not only the decision -----------------------------------------
    // KeepRegistered is the only place that turns "auto-restart is switched off" into "there is no task". The effects
    // are injected here, because the real Register/Unregister would call schtasks.exe and, on a machine with Asterly
    // installed, delete a task that belongs to the person sitting at it.

    [Fact]
    public void DisablingAutoRestartRemovesTheTaskAndNeverRegistersOne()
    {
        var registered = 0;
        var unregistered = 0;

        Assert.True(WatchdogTask.KeepRegistered(
            Exe,
            autoRestartEnabled: false,
            log: NullLog,
            register: _ => { registered++; return true; },
            unregister: () => { unregistered++; return true; }));

        // The documented opt-out has to take the persistence away, not just stop using it.
        Assert.Equal(1, unregistered);
        Assert.Equal(0, registered);
    }

    [Fact]
    public void EnablingAutoRestartNeverAsksForRemoval()
    {
        var unregistered = 0;

        Assert.True(WatchdogTask.KeepRegistered(
            Exe,
            autoRestartEnabled: true,
            log: NullLog,
            register: _ => true,
            unregister: () => { unregistered++; return true; }));

        Assert.Equal(0, unregistered);
    }

    [Fact]
    public void RemovingTheTaskBecauseSettingsAskedForItSaysWhyInTheLog()
    {
        var lines = new List<string>();

        Assert.True(WatchdogTask.KeepRegistered(
            Exe,
            autoRestartEnabled: false,
            log: lines.Add,
            run: args => args[0] == "/query" ? (0, "SUCCESS") : (0, "The task was deleted.")));

        // Silent removal is as unhelpful as silent persistence: support needs to see which rule removed it.
        Assert.Single(lines);
        Assert.Contains("auto-restart", lines[0], StringComparison.OrdinalIgnoreCase);
        Assert.Contains("removed", lines[0], StringComparison.OrdinalIgnoreCase);
        Assert.Contains("switched off", lines[0], StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RemovalIsNotReportedAsSuccessWhenSchtasksRefusesIt()
    {
        var lines = new List<string>();

        Assert.False(WatchdogTask.KeepRegistered(
            Exe,
            autoRestartEnabled: false,
            log: lines.Add,
            run: args => args[0] == "/query" ? (0, "SUCCESS") : (1, "ERROR: Access is denied.")));

        Assert.NotEmpty(lines);
    }

    [Fact]
    public void EnablingAutoRestartRegistersTheTask()
    {
        var registered = 0;

        Assert.True(WatchdogTask.KeepRegistered(
            Exe,
            autoRestartEnabled: true,
            log: NullLog,
            register: path => { registered++; Assert.Equal(Exe, path); return true; }));

        Assert.Equal(1, registered);
    }

    // ---- #235: the task was missing on a non-English machine and desktop.log said nothing about it -----------------
    // Both the "already registered" shortcut and the delete-retry decided by matching English words inside schtasks'
    // output. Windows localises that text, so on an Italian install an absent task answered "present": the register
    // call never ran and there was no failure to log. These cases pin the exit-code rule and the log lines around it.

    [Fact]
    public void TheTaskIsReRegisteredEvenWhenTheQuerySaysItAlreadyExists()
    {
        // Amends the test that used to pin the opposite. Skipping /create is what hid #235, and it also left a task
        // pointing at an executable a repair install had moved; /f makes the re-create idempotent, so always asking is
        // both self-healing and free of the machine-dependent answer. The fake proves the probe is not consulted: it
        // answers "present" to the query and the create still runs.
        var commands = new List<string>();

        Assert.True(WatchdogTask.KeepRegistered(
            Exe,
            autoRestartEnabled: true,
            log: NullLog,
            run: args =>
            {
                commands.Add(args[0]);
                return (0, "SUCCESS");
            }));

        Assert.Equal(["/create"], commands);
    }

    [Fact]
    public void ANonzeroExitCodeIsTheOnlyThingThatMeansTheTaskIsAbsent()
    {
        Assert.True(WatchdogTask.ExitCodeMeansPresent(0));
        Assert.False(WatchdogTask.ExitCodeMeansPresent(1));    // schtasks' ordinary failure, in any language
        Assert.False(WatchdogTask.ExitCodeMeansPresent(-1));   // schtasks could not be started at all
    }

    [Fact]
    public void TheQueryCarriesTheTaskNameSoASuccessfulRunIsNotGuessedFromText()
    {
        Assert.Contains(WatchdogTask.TaskName, WatchdogTask.BuildQueryArguments());
        Assert.DoesNotContain("/f", WatchdogTask.BuildQueryArguments());
    }

    [Fact]
    public void RegistrationLogsItsSuccessSoASilentFailureHasNowhereToHide()
    {
        var lines = new List<string>();

        Assert.True(WatchdogTask.Register(Exe, lines.Add, run: _ => (0, "SUCCESS: The scheduled task was successfully created.")));

        Assert.Single(lines);
        Assert.Contains("registered", lines[0], StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RegistrationFailureLogsTheExitCodeWithoutEchoingTheCommand()
    {
        var lines = new List<string>();

        Assert.False(WatchdogTask.Register(Exe, lines.Add, run: _ => (1, "ERROR: Impossibile trovare l'attività.")));

        Assert.Single(lines);
        Assert.Contains("Could not register", lines[0], StringComparison.Ordinal);
        Assert.Contains("exit 1", lines[0], StringComparison.Ordinal);
        Assert.DoesNotContain("--watch", lines[0], StringComparison.Ordinal);
        Assert.DoesNotContain(Exe, lines[0], StringComparison.Ordinal);
    }

    [Fact]
    public void RemovingATaskThatIsNotThereSucceedsQuietlyWhateverLanguageTheErrorIsIn()
    {
        // The uninstaller runs this on every machine, including the ones that never had the task.
        var lines = new List<string>();

        Assert.True(WatchdogTask.Unregister(
            lines.Add,
            run: args => args[0] == "/delete" ? (1, "ERROR: Impossibile trovare l'attività \"AsterlyWatchdog\".") : (1, string.Empty)));

        Assert.Empty(lines);
    }

    [Fact]
    public void ADeleteThatFailedOnATaskStillPresentIsReportedAsFailure()
    {
        var lines = new List<string>();

        Assert.False(WatchdogTask.Unregister(
            lines.Add,
            run: args => args[0] == "/delete" ? (1, "ERROR: Access is denied.") : (0, string.Empty)));

        Assert.Single(lines);
        Assert.Contains("Could not remove", lines[0], StringComparison.Ordinal);
    }

    [Fact]
    public void ASchtasksThatCannotEvenStartIsNotQuietlyTreatedAsNoTask()
    {
        var lines = new List<string>();

        Assert.False(WatchdogTask.Unregister(lines.Add, run: _ => (-1, "Win32Exception")));

        Assert.Single(lines);
        Assert.Contains("could not run schtasks", lines[0], StringComparison.Ordinal);
    }

    [Fact]
    public void ADeleteIsStillAttemptedWhenTheQueryCouldNotProveTheTaskWasGone()
    {
        // #235 review, finding 1: schtasks answers exit 1 both for "the task cannot be found" and for a generic
        // failure such as the Task Scheduler service being stopped. Reading that as proven absence meant an opted-out
        // user kept AsterlyWatchdog scheduled forever, with a successful return and no line - #234's bug class on the
        // failure path. Asking is what turns "we guessed" into "we tried", and it succeeds as soon as the service is
        // back, without ever reporting a removal that did not happen.
        var commands = new List<string>();

        Assert.True(WatchdogTask.Unregister(
            NullLog,
            run: args =>
            {
                commands.Add(args[0]);
                return args[0] == "/query" ? (1, "ERROR: Il servizio Utilità di pianificazione non è in esecuzione.") : (0, "SUCCESS: The task was deleted.");
            }));

        Assert.Equal(["/query", "/delete"], commands);
    }

    [Fact]
    public void ADeleteThatSucceededAfterAnInconclusiveQuerySaysTheTaskIsGoneAndWhy()
    {
        var lines = new List<string>();

        Assert.True(WatchdogTask.Unregister(
            lines.Add,
            WatchdogTask.AutoRestartDisabledReason,
            run: args => args[0] == "/query" ? (1, string.Empty) : (0, "SUCCESS: The task was deleted.")));

        Assert.Single(lines);
        Assert.Contains("removed", lines[0], StringComparison.OrdinalIgnoreCase);
        Assert.Contains("switched off", lines[0], StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AnInconclusiveQueryAndDeleteIsNotReportedAsAnErrorOnEveryLaunch()
    {
        // The residual, pinned so it is a documented tradeoff instead of an accident: an absent task and a machine
        // whose Task Scheduler is stopped both answer nonzero, and no exit code separates them. Reporting the second
        // as a failure would write an alarming line on every launch of a user who legitimately opted out, so the
        // silence stays - after the delete above has actually been tried. Separating the two needs schtasks' real
        // stream/exit behaviour on a machine, which this suite must never invoke.
        var commands = new List<string>();
        var lines = new List<string>();

        Assert.True(WatchdogTask.Unregister(
            lines.Add,
            WatchdogTask.AutoRestartDisabledReason,
            run: args =>
            {
                commands.Add(args[0]);
                return (1, "ERROR: Impossibile trovare l'attività.");
            }));

        Assert.Equal(["/query", "/delete"], commands);
        Assert.Empty(lines);
    }

    // ---- #240: re-registering while an instance of the task is already running --------------------------------------
    // Observed on a real Windows 11 machine (supervisor, recorded in #240): a forced /create over a *running* task
    // exits 0, and the running instance is neither restarted nor killed. So the behaviour this product relies on is
    // "an overlap is an ordinary registration": no launch-time warning, and no extra probe whose answer would have to
    // be interpreted. These two cases pin both halves, so a future change to the register path cannot quietly put the
    // noise back (the #235 bug class, on the opposite side of the coin).

    [Fact]
    public void ReRegisteringWhileAnInstanceOfTheTaskIsRunningIsNotAWarning()
    {
        var lines = new List<string>();

        // Exactly what schtasks answers for a forced create over a running task, per the observation above.
        Assert.True(WatchdogTask.Register(Exe, lines.Add, run: _ => (0, "SUCCESS: The task was successfully created.")));

        Assert.Single(lines);
        Assert.Contains("registered", lines[0], StringComparison.OrdinalIgnoreCase);
        // The line a healthy install must never write: support reads it as "no watchdog on this machine".
        Assert.DoesNotContain("Could not register", lines[0], StringComparison.Ordinal);
    }

    [Fact]
    public void TheOverlapIsSettledByTheTaskDefinitionInsteadOfByAnExtraQuery()
    {
        var commands = new List<string>();
        var lines = new List<string>();
        string? xml = null;

        Assert.True(WatchdogTask.KeepRegistered(
            Exe,
            autoRestartEnabled: true,
            log: lines.Add,
            run: args =>
            {
                commands.Add(args[0]);
                xml = File.ReadAllText(ValueAfter(args, "/xml"));
                return (0, "SUCCESS: The task was successfully created.");
            }));

        // A /query before the create is exactly where a per-launch warning would come back from: its answer changes with
        // language and with whether an instance is running, which is what made #235 silent. The overlap is instead
        // declared in the definition - IgnoreNew - so the second instance never starts even if a launch races the watch.
        Assert.Equal(["/create"], commands);
        Assert.Contains("<MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>", xml, StringComparison.Ordinal);
        Assert.Single(lines);
    }

    /// <summary>The argument that follows a switch, so the test states the pair instead of a position.</summary>
    private static string ValueAfter(string[] arguments, string switchName)
    {
        var index = Array.IndexOf(arguments, switchName);
        Assert.True(index >= 0 && index + 1 < arguments.Length, $"{switchName} has no value in: {string.Join(' ', arguments)}");
        return arguments[index + 1];
    }
}
