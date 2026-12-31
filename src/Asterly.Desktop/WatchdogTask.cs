using System.Diagnostics;

namespace Asterly.Desktop;

/// <summary>
/// Issue #209 part 2: owns the one per-user scheduled task that runs <c>Asterly.exe --watch</c> every minute. It is
/// registered from the app on a successful start (so an existing install self-heals without a new installer) and
/// removed by the uninstaller through <c>Asterly.exe --unregister-watchdog</c>.
/// </summary>
/// <remarks>
/// Security note: the task action is a fixed string built from <see cref="Environment.ProcessPath"/> and a literal
/// flag - nothing in it comes from user input, chat content, settings files or the database. The path is still
/// refused when it contains a quote or a control character, because it is embedded inside schtasks' /tr quoting; a
/// suspicious install location must mean "no watchdog", never "a command line we did not intend to run".
/// </remarks>
internal static class WatchdogTask
{
    /// <summary>Fixed task name; the uninstaller and the register call must agree on it exactly.</summary>
    internal const string TaskName = "AsterlyWatchdog";

    /// <summary>Minutes between evaluations. One minute is the finest schtasks interval that survives a laptop sleep.</summary>
    internal const int IntervalMinutes = 1;

    /// <summary>
    /// Builds the register arguments. Pure and separated from execution so no test ever calls schtasks. The task comes
    /// from an XML definition (<see cref="BuildTaskXml"/>) because plain <c>/sc minute</c> tasks get Task Scheduler's
    /// power defaults, which skip the watcher on battery (issue 300).
    /// </summary>
    internal static string[] BuildRegisterArguments(string xmlPath) =>
    [
        "/create",
        "/tn", TaskName,
        "/xml", xmlPath,
        "/f",
    ];

    /// <summary>
    /// The task definition: every <see cref="IntervalMinutes"/> minute(s) run the quoted-free executable with the literal
    /// <c>--watch</c> flag, as the current user's interactive token, and - the point of issue 300 - on battery too, both
    /// when starting and when the charger is pulled. The path is XML-escaped; callers have already refused quotes and
    /// control characters in it (<see cref="IsSafeExecutablePath"/>).
    /// </summary>
    internal static string BuildTaskXml(string exePath, DateTime startBoundaryLocal)
    {
        var command = System.Security.SecurityElement.Escape(exePath);
        var start = startBoundaryLocal.ToString("yyyy-MM-dd'T'HH:mm:00", System.Globalization.CultureInfo.InvariantCulture);
        return $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <Principals>
                <Principal id="Author">
                  <LogonType>InteractiveToken</LogonType>
                  <RunLevel>LeastPrivilege</RunLevel>
                </Principal>
              </Principals>
              <Settings>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
              </Settings>
              <Triggers>
                <TimeTrigger>
                  <StartBoundary>{start}</StartBoundary>
                  <Repetition>
                    <Interval>PT{IntervalMinutes}M</Interval>
                  </Repetition>
                </TimeTrigger>
              </Triggers>
              <Actions Context="Author">
                <Exec>
                  <Command>{command}</Command>
                  <Arguments>--watch</Arguments>
                </Exec>
              </Actions>
            </Task>
            """;
    }

    /// <summary>Builds the removal arguments, used by the uninstaller and by a policy that was switched off.</summary>
    internal static string[] BuildUnregisterArguments() => ["/delete", "/tn", TaskName, "/f"];

    /// <summary>Builds the probe arguments. Separated from execution so no test ever calls schtasks.</summary>
    internal static string[] BuildQueryArguments() => ["/query", "/tn", TaskName, "/fo", "LIST", "/nh"];

    /// <summary>
    /// Whether <paramref name="exePath"/> can be embedded in /tr without breaking out of its quotes. A path with a
    /// double quote or any control character (CR/LF included, which is what would split a command) is refused.
    /// </summary>
    internal static bool IsSafeExecutablePath(string? exePath) =>
        !string.IsNullOrWhiteSpace(exePath)
        && !exePath.Contains('"', StringComparison.Ordinal)
        && !exePath.Any(char.IsControl);

    /// <summary><c>schtasks.exe</c> exited 0. The only exit code that proves anything about the task.</summary>
    internal const int SuccessExit = 0;

    /// <summary>Sentinel for "schtasks never reported": it could not start, or did not exit in time.</summary>
    internal const int CannotRunExit = -1;

    /// <summary>The rule quoted in the log when a settings opt-out is what deleted the task (#234).</summary>
    internal const string AutoRestartDisabledReason = "auto-restart is switched off in the settings";

    /// <summary>
    /// #235: the one rule that decides presence. schtasks answers exit 0 when the task exists and nonzero when it does
    /// not, and an exit code is the same in every language. The old code read the text instead - "cannot find" - and
    /// Windows localises that, so on a non-English machine an absent task looked present, <c>/create</c> was skipped and
    /// nothing logged, which is exactly how 1.17.5 installed with no watchdog.
    /// </summary>
    public static bool ExitCodeMeansPresent(int exitCode) => exitCode == SuccessExit;

    /// <summary>
    /// Registers (or re-registers, <c>/f</c>) the task. Returns false when it refused or failed; never throws.
    /// </summary>
    /// <remarks>
    /// <paramref name="log"/> is required, unlike the old optional parameter that fell back to
    /// <see cref="Program.AppendLog"/>: the supervisor's own failure paths log, and a unit test that omitted the sink
    /// used to append real lines ("Auto-restart ... C:\app\Asterly.exe", "Access to the path ... is denied") to the
    /// desktop.log of whoever ran the suite. A test now has to say where its lines go. <paramref name="run"/> exists so
    /// the outcome handling - including #235's exit-code rule - is testable without ever reaching schtasks.exe.
    /// </remarks>
    public static bool Register(string? exePath, Action<string> log, Func<string[], (int ExitCode, string Output)>? run = null)
    {
        if (!IsSafeExecutablePath(exePath))
        {
            log("Auto-restart watchdog not registered: the executable path is not a safe task action.");
            return false;
        }

        var xmlPath = Path.Combine(Path.GetTempPath(), $"asterly-watchdog-{Guid.NewGuid():N}.xml");
        int exitCode;
        string output;
        try
        {
            File.WriteAllText(xmlPath, BuildTaskXml(exePath!, DateTime.Now), System.Text.Encoding.Unicode);
            (exitCode, output) = (run ?? RunSchtasks)(BuildRegisterArguments(xmlPath));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log($"Could not register the auto-restart watchdog task: could not write its definition ({ex.GetType().Name}).");
            return false;
        }
        finally
        {
            try
            {
                File.Delete(xmlPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A leftover definition in %TEMP% is harmless; never let cleanup change the outcome.
            }
        }

        if (exitCode == SuccessExit)
        {
            log($"Auto-restart watchdog task registered; it evaluates every {IntervalMinutes} minute(s).");
            return true;
        }

        log($"Could not register the auto-restart watchdog task: {Outcome(exitCode, output)}.");
        return false;
    }

    /// <summary>
    /// Removes the task, always asking schtasks to delete it. A task that turns out not to be there is a success
    /// without a log line: the uninstaller runs this on machines that never had it, and that is the expected case, not
    /// a reportable one.
    /// </summary>
    /// <remarks>
    /// #235 review: the probe decides nothing on its own. schtasks answers exit 1 both for "the task cannot be found"
    /// and for a generic failure such as a stopped Task Scheduler service, so a nonzero probe means "absent or
    /// unreachable" and skipping the delete there left an opted-out user's task scheduled with a true return and no
    /// line - #234's bug class on the failure path. The delete is therefore always attempted; its own exit code, read
    /// together with what the probe proved, is the only evidence that counts.
    /// </remarks>
    /// <param name="reason">
    /// Why the removal is happening, when the caller knows and a reader of the log would not guess it
    /// (<c>KeepRegistered</c> passes the settings rule). Omit it for the uninstaller, which has no rule to quote.
    /// </param>
    public static bool Unregister(Action<string> log, string? reason = null, Func<string[], (int ExitCode, string Output)>? run = null)
    {
        var probe = (run ?? RunSchtasks)(BuildQueryArguments());
        if (probe.ExitCode == CannotRunExit)
        {
            // Without a probe we cannot tell "already gone" from "still scheduled", so we do not delete anything and we
            // say so: guessing here is how a machine keeps a persistence entry nobody asked for.
            log($"Could not remove the auto-restart watchdog task{(reason is null ? "" : ", " + reason)}: could not run schtasks ({probe.Output}).");
            return false;
        }

        var (exitCode, output) = (run ?? RunSchtasks)(BuildUnregisterArguments());
        if (exitCode == SuccessExit)
        {
            log($"Auto-restart watchdog task removed{(reason is null ? "." : ": " + reason + ".")}");
            return true;
        }

        // A refused delete is a failure only where something was there to fail on - the probe proved that - or where
        // schtasks stopped answering midway. Otherwise it is the quiet, expected absence: warning about it would put an
        // alarming line in desktop.log on every launch of a user who legitimately opted out.
        if (ExitCodeMeansPresent(probe.ExitCode) || exitCode == CannotRunExit)
        {
            log($"Could not remove the auto-restart watchdog task{(reason is null ? "" : ", " + reason)}: {Outcome(exitCode, output)}.");
            return false;
        }

        return true;
    }

    /// <summary>
    /// Makes the scheduled task agree with the settings, which is what #234 was missing: <c>Enabled=false</c> stopped
    /// the restarts but left <c>AsterlyWatchdog</c> installed, so a user who opted out kept a per-minute persistence
    /// entry implementing a behaviour they had turned off. Callers keep the decision about <em>whether this machine may
    /// have persistence at all</em> (the HKCU Run key, see <c>TrayApplicationContext.ToggleAutoStart</c>); this only
    /// reconciles the task with the restart settings inside that gate, and never registers on a machine that did not
    /// ask for sign-in start.
    /// </summary>
    /// <returns>True when the task now matches the settings; false when the change could not be made.</returns>
    internal static bool KeepRegistered(
        string? exePath,
        bool autoRestartEnabled,
        Action<string> log,
        Func<string?, bool>? register = null,
        Func<bool>? unregister = null,
        Func<string[], (int ExitCode, string Output)>? run = null)
    {
        register ??= path => Register(path, log, run);
        unregister ??= () => Unregister(log, AutoRestartDisabledReason, run);

        if (!autoRestartEnabled)
        {
            // Unregister() owns the whole decision: it asks for the delete, stays quiet when nothing was there, and
            // logs when something was there and refused, or when schtasks could not answer at all. Probing again here
            // would add a second answer that, once "unknown" meant "absent", could skip the removal in silence - the
            // exact class of silence #235 is about. The cost is two schtasks runs per launch for a machine that opted
            // out of restarts but kept sign-in start, on this background task, with the 15-second guard inside
            // RunSchtasks; correctness about a persistence entry outranks one extra process spawn.
            return unregister();
        }

        // #235: register unconditionally rather than asking schtasks first. /f makes the create idempotent, the answer
        // of the probe was never reliable across languages, and a task left behind by a repair install that moved the
        // folder had to be overwritten, not admired. One extra schtasks per successful launch is the whole cost.
        return register(exePath);
    }

    private static Process Start(string[] arguments)
    {
        var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = "schtasks.exe",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            }
        };
        foreach (var argument in arguments)
        {
            process.StartInfo.ArgumentList.Add(argument);
        }

        return process;
    }

    /// <summary>
    /// Runs schtasks and reports the exit code plus its output, never the command line. A process that could not start
    /// or did not exit in time reports <see cref="CannotRunExit"/>, which no caller may read as "the task is absent".
    /// </summary>
    private static (int ExitCode, string Output) RunSchtasks(string[] arguments)
    {
        try
        {
            using var process = Start(arguments);
            process.Start();
            // Both streams must be drained or a full buffer can deadlock the wait below.
            var stdout = process.StandardOutput.ReadToEnd();
            var stderr = process.StandardError.ReadToEnd();
            process.WaitForExit(15_000);
            if (!process.HasExited)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException)
                {
                    // Already gone between the wait and the kill: the outcome below is the same.
                }

                return (CannotRunExit, "schtasks did not exit within 15 seconds");
            }

            var text = $"{stdout}{stderr}".Trim();
            return (process.ExitCode, text);
        }
        catch (Exception ex)
        {
            // No task, no restart: the app behaves exactly as it did before #209, which is a visible outcome.
            return (CannotRunExit, $"{ex.GetType().Name}");
        }
    }

    /// <summary>
    /// Exit code and schtasks' own message, truncated. Nothing echoes the command line, so an install path cannot leak
    /// into a log that support bundles collect later.
    /// </summary>
    private static string Outcome(int exitCode, string output)
    {
        var code = exitCode == CannotRunExit ? "could not run" : exitCode.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return $"exit {code}, output: {(output.Length > 200 ? output[..200] : output)}";
    }
}
