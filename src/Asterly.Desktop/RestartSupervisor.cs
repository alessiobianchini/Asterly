using System.Diagnostics;
using Asterly.Api.Orchestration;
using Microsoft.Extensions.Configuration;

namespace Asterly.Desktop;

/// <summary>What the keeper decided to do on one evaluation of the evidence.</summary>
internal enum SupervisorDecision
{
    /// <summary>Nothing to do: a healthy run, an exit the user asked for, or no evidence of a crash.</summary>
    None,

    /// <summary>The previous run vanished and the crash-loop cap leaves room to try again.</summary>
    Restart,

    /// <summary>The previous run vanished but the cap is exhausted; the app stays stopped until started by hand.</summary>
    GiveUp,
}

/// <summary>
/// Issue #209 part 2: the process that starts Asterly again after it stops on its own. It runs as
/// <c>Asterly.exe --watch</c> from a per-user scheduled task once a minute and never touches the app's single-instance
/// mutex (<see cref="Program.Main"/>), so a running watcher cannot turn a user's launch into a browser window.
/// </summary>
/// <remarks>
/// The decision itself is <see cref="Decide"/>, a pure function of the evidence, which is what makes the acceptance
/// matrix testable without processes or timers. <see cref="SessionJournal.ShouldRestartNow"/> is not the entry point
/// here because the keeper must also tell a healthy run from a vanished one, and must distinguish "capped" from
/// "switched off" so a crash loop is reported once instead of retried silently. Every effect is injectable: no test
/// starts a process, waits, or writes to the real log.
/// </remarks>
internal sealed class RestartSupervisor
{
    /// <summary>Phrase that marks the "we stopped trying" line in desktop.log; the tests pin it, so keep them in step.</summary>
    internal const string GiveUpPhrase = "Restart cap reached";

    /// <summary>
    /// Phrase that marks the #1041 skip in desktop.log. Pinned by tests on both sides: the line has to be there while an
    /// installer runs, and must not appear when none is.
    /// </summary>
    internal const string SetupSkipPhrase = "Auto-restart skipped while Setup is running";

    /// <summary>Minutes between two evaluations when the keeper runs from the task instead of from a test.</summary>
    internal static readonly TimeSpan TickInterval = TimeSpan.FromMinutes(1);

    /// <summary>Upper bound on one watchdog process; the scheduled task starts a fresh one every minute.</summary>
    internal static readonly TimeSpan MaxWatchRun = TimeSpan.FromHours(6);

    private readonly SessionJournal _journal;
    private readonly RestartPolicyOptions _options;
    private readonly string _exePath;
    private readonly TimeProvider _time;
    private readonly Func<int, bool> _isAlive;
    private readonly Func<bool> _setupIsRunning;
    private readonly Action<string>? _startProcess;
    private readonly Action<string> _log;

    /// <param name="log">
    /// Where this supervisor explains itself. Required on purpose (#234): it used to default to
    /// <see cref="Program.AppendLog"/>, so a test that forgot to inject a collector appended real lines - including
    /// "Access to the path … is denied" from a simulated unwritable file - to the machine's own desktop.log.
    /// Production call sites pass that method explicitly.
    /// </param>
    /// <param name="setupIsRunning">
    /// Whether an installer holds the executable right now (#1041). Optional with the real probe as default, exactly
    /// like <paramref name="isAlive"/>: tests inject an answer so they never touch a machine-global named object,
    /// production gets <see cref="SetupGuard.IsRunning"/>.
    /// </param>
    public RestartSupervisor(
        SessionJournal journal,
        RestartPolicyOptions options,
        string exePath,
        Action<string> log,
        TimeProvider? timeProvider = null,
        Func<int, bool>? isAlive = null,
        Action<string>? startProcess = null,
        Func<bool>? setupIsRunning = null)
    {
        _journal = journal;
        _options = options;
        _exePath = exePath;
        _time = timeProvider ?? TimeProvider.System;
        _isAlive = isAlive ?? ProcessLiveness.IsAlive;
        _setupIsRunning = setupIsRunning ?? SetupGuard.IsRunning;
        _startProcess = startProcess;
        _log = log;
    }

    /// <summary>
    /// The one definition of "this settings file asks for automatic restarts", shared by the decision
    /// (<see cref="Decide"/>) and by the persistence that implements it (<see cref="WatchdogTask"/>). #234 was exactly
    /// the gap between the two: <c>Enabled=false</c> and <c>MaxRestarts=0</c> both make <see cref="Decide"/> return
    /// <see cref="SupervisorDecision.None"/>, so a task left registered was a per-minute process deciding to do
    /// nothing. Unreadable settings answer <c>true</c> here, because <see cref="ReadOptions"/> falls back to the
    /// defaults and staying down is the bug #209 exists to fix.
    /// </summary>
    internal static bool WillRestartAnything(RestartPolicyOptions options) => options.Enabled && options.MaxRestarts > 0;

    /// <summary>
    /// The contract of #209 in four checks, in an order that must not change: switched off, still running, not a
    /// crash, and only then the crash-loop cap. A deliberate Exit beats any number of earlier crashes.
    /// </summary>
    public static SupervisorDecision Decide(
        DateTimeOffset now,
        LastExitKind lastExit,
        bool processAlive,
        IReadOnlyList<DateTimeOffset> recentRestarts,
        RestartPolicyOptions options)
    {
        if (!options.Enabled || processAlive || lastExit != LastExitKind.Running)
        {
            return SupervisorDecision.None;
        }

        if (options.ShouldRestart(now, recentRestarts, deliberateExit: false))
        {
            return SupervisorDecision.Restart;
        }

        // Cap exhausted rather than switched off - there is something to explain, once, not every minute.
        return options.MaxRestarts > 0 ? SupervisorDecision.GiveUp : SupervisorDecision.None;
    }

    /// <summary>Evaluates the evidence on disk and acts on it. Nothing in here may throw at the loop.</summary>
    public void Tick()
    {
        var now = _time.GetUtcNow();
        var lastExit = _journal.ReadLastExit();
        if (lastExit != LastExitKind.Running)
        {
            // A run that said goodbye, or no evidence: restarting either would undo a choice the user made.
            _journal.ClearGiveUpNotice();
            return;
        }

        var pid = _journal.ReadRunningPid();
        if (pid is null)
        {
            // A marker from before PIDs were recorded. Guessing "dead" would restart over a live tray.
            return;
        }

        if (_isAlive(pid.Value))
        {
            return;
        }

        // #1041, and before the cap is consulted on purpose: a ten-minute install spans ten ticks, and ticks that
        // recorded an attempt would let the cap answer "give up" over an installer that never crashed. The run is known
        // to be down here, so this line appears only when a restart was actually due - not once a minute during an
        // install of a healthy app.
        if (_setupIsRunning())
        {
            _log(SetupSkipPhrase + ": the executable is being replaced, so this turn is skipped and retried next tick.");
            return;
        }

        switch (Decide(now, lastExit, processAlive: false, _journal.ReadRestartAttempts(), _options))
        {
            case SupervisorDecision.Restart:
                // Fail closed: an attempt we could not write down is an attempt we cannot count on the next tick, and
                // an empty attempt log reads as "under the cap". Restarting then would restart every minute forever.
                if (!_journal.RecordRestart(now, _options.Window))
                {
                    _log("Auto-restart skipped: " + _journal.AttemptsFilePath +
                         " is not writable, so the crash-loop cap cannot be counted. Asterly is left stopped; make " +
                         "that file writable or start Asterly yourself.");
                    break;
                }

                _journal.ClearGiveUpNotice();
                _log($"Auto-restart: the previous run (PID {pid.Value}) ended without a reason, starting {_exePath}.");
                Start();
                break;

            case SupervisorDecision.GiveUp when !_journal.GiveUpNoticeExists():
                _journal.WriteGiveUpNotice(now);
                _log($"{GiveUpPhrase}: {_options.MaxRestarts} restarts inside " +
                     $"{(int)_options.Window.TotalMinutes} minutes, leaving Asterly stopped until it is started again.");
                break;
        }
    }

    /// <summary>
    /// Entry point for <c>Asterly.exe --watch</c>. Runs for a bounded time so a tick skipped while the machine slept
    /// cannot leave an orphan spinning; the task starts a fresh one each minute. The cap comes from the file, not from
    /// memory, so restarting this process cannot defeat it.
    /// </summary>
    internal static async Task RunWatchAsync(CancellationToken cancellationToken = default)
    {
        var dataDir = Program.DataDir;
        Directory.CreateDirectory(dataDir);
        var journal = new SessionJournal(dataDir, Program.AppendLog);
        var options = ReadOptions(dataDir, Program.AppendLog);
        var exePath = Environment.ProcessPath
            ?? Path.Combine(dataDir, "Asterly.exe");
        var supervisor = new RestartSupervisor(journal, options, exePath, Program.AppendLog);
        var until = DateTimeOffset.UtcNow + MaxWatchRun;

        // #234: a policy that cannot restart anything has no reason to be awake. The scheduled task is normally removed
        // when the settings say so (WatchdogTask.KeepRegistered), but a settings change between two firings, or a
        // machine where that removal failed, must not leave a watcher running for six hours to evaluate a decision that
        // is already known. Checked once here, not per tick: the task owns the schedule, and a long-lived watcher must
        // not start second-guessing a file that can change under it.
        if (!WillRestartAnything(options))
        {
            Program.AppendLog("Watchdog stopped before watching: the settings switch off auto-restart.");
            return;
        }

        // Past the check above, Enabled is necessarily true and MaxRestarts necessarily positive; the only number worth
        // printing is the cap.
        Program.AppendLog($"Watchdog started ({options.MaxRestarts} restarts per {(int)options.Window.TotalMinutes} minutes).");

        try
        {
            while (!cancellationToken.IsCancellationRequested && DateTimeOffset.UtcNow < until)
            {
                supervisor.Tick();
                await Task.Delay(TickInterval, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Expected when the session ends.
        }
    }

    /// <summary>
    /// Reads "Resilience:AutoRestart:*" from the same <c>appsettings.user.json</c> the API reads (next to the
    /// database, see <c>AsterlyHost.AddUserConfigurationFile</c>). Defaults apply if it is missing or unreadable: a
    /// keeper that cannot parse its settings must still restart, because staying down is the bug this issue is about.
    /// </summary>
    /// <remarks>
    /// The fail-open above is deliberate and pinned by a test, and it is why <see cref="WatchdogTask.KeepRegistered"/>
    /// must never be reached with settings this method could not read: unreadable settings mean "restart", so the task
    /// stays. Callers read the settings once and pass the same answer to both halves.
    /// </remarks>
    internal static RestartPolicyOptions ReadOptions(string dataDir, Action<string> log)
    {
        try
        {
            var path = Path.Combine(dataDir, "appsettings.user.json");
            if (!File.Exists(path))
            {
                return RestartPolicyOptions.Read(null);
            }

            var configuration = new ConfigurationBuilder()
                .AddJsonFile(path, optional: true, reloadOnChange: false)
                .Build();
            return RestartPolicyOptions.Read(configuration);
        }
        catch (Exception ex)
        {
            log($"Could not read the restart settings, using defaults: {ex.GetType().Name}");
            return RestartPolicyOptions.Read(null);
        }
    }

    private void Start()
    {
        if (_startProcess is { } injected)
        {
            injected(_exePath);
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(_exePath) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            // Logged, not thrown: the next tick retries, and the cap eventually decides enough is enough.
            _log($"Could not start Asterly: {ex.Message}");
        }
    }

    /// <summary>
    /// PID reuse means a foreign process can answer here and hold the app down until the attempt file prunes itself.
    /// Guessing "alive" on an unreadable process is deliberate: the worst case is today's behaviour (no automatic
    /// restart), while guessing "dead" would launch a second tray that only opens a browser and quits.
    /// </summary>
    internal static class ProcessLiveness
    {
        public static bool IsAlive(int pid)
        {
            try
            {
                using var process = Process.GetProcessById(pid);
                return !process.HasExited;
            }
            catch (ArgumentException)
            {
                return false; // No such process: the run vanished.
            }
            catch (InvalidOperationException)
            {
                return false; // The handle refers to a process that has already exited.
            }
            catch
            {
                return true; // Cannot rule it out, so do not restart over it.
            }
        }
    }
}
