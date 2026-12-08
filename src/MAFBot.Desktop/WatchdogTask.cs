using System.Diagnostics;

namespace MAFBot.Desktop;

/// <summary>
/// Issue #209 part 2: owns the one per-user scheduled task that runs <c>MAFBot.exe --watch</c> every minute. It is
/// registered from the app on a successful start (so an existing install self-heals without a new installer) and
/// removed by the uninstaller through <c>MAFBot.exe --unregister-watchdog</c>.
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

    /// <summary>Builds the register arguments. Pure and separated from execution so no test ever calls schtasks.</summary>
    internal static string[] BuildRegisterArguments(string exePath) =>
    [
        "/create",
        "/tn", TaskName,
        "/tr", BuildAction(exePath),
        "/sc", "minute",
        "/mo", IntervalMinutes.ToString(System.Globalization.CultureInfo.InvariantCulture),
        "/f",
    ];

    /// <summary>Builds the removal arguments, used by the uninstaller and by a policy that was switched off.</summary>
    internal static string[] BuildUnregisterArguments() => ["/delete", "/tn", TaskName, "/f"];

    /// <summary>The quoted command the task runs. Literal flag only, never derived from configuration content.</summary>
    internal static string BuildAction(string exePath) => $"\"{exePath}\" --watch";

    /// <summary>
    /// Whether <paramref name="exePath"/> can be embedded in /tr without breaking out of its quotes. A path with a
    /// double quote or any control character (CR/LF included, which is what would split a command) is refused.
    /// </summary>
    internal static bool IsSafeExecutablePath(string? exePath) =>
        !string.IsNullOrWhiteSpace(exePath)
        && !exePath.Contains('"', StringComparison.Ordinal)
        && !exePath.Any(char.IsControl);

    /// <summary>Registers (or re-registers, <c>/f</c>) the task. Returns false when it refused or failed; never throws.</summary>
    /// <remarks>
    /// <paramref name="log"/> is required, unlike the old optional parameter that fell back to
    /// <see cref="Program.AppendLog"/>: the supervisor's own failure paths log, and a unit test that omitted the sink
    /// used to append real lines ("Auto-restart ... C:\app\MAFBot.exe", "Access to the path ... is denied") to the
    /// desktop.log of whoever ran the suite. A test now has to say where its lines go.
    /// </remarks>
    public static bool Register(string? exePath, Action<string> log)
    {
        if (!IsSafeExecutablePath(exePath))
        {
            log("Auto-restart watchdog not registered: the executable path is not a safe task action.");
            return false;
        }

        return Run(BuildRegisterArguments(exePath!), "register", log);
    }

    /// <summary>Removes the task. Missing task is a success: the uninstaller runs this on machines that never had it.</summary>
    public static bool Unregister(Action<string> log) => Run(BuildUnregisterArguments(), "remove", log);

    /// <summary>
    /// Whether the task is already installed, so a healthy install does not re-run <c>schtasks /create</c> on every
    /// launch. Conservative by design: any error that is not a clear "not found" is reported as present, because the
    /// safe mistake is to leave one task alone, not to create a second competing entry.
    /// </summary>
    public static bool Exists()
    {
        try
        {
            using var process = Start(["/query", "/tn", TaskName, "/fo", "LIST", "/nh"]);
            process.Start();
            var stdout = process.StandardOutput.ReadToEnd();
            var stderr = process.StandardError.ReadToEnd();
            process.WaitForExit(10_000);
            if (!process.HasExited || process.ExitCode == 0)
            {
                return true;
            }

            var text = $"{stdout}{stderr}";
            return !text.Contains("cannot find", StringComparison.OrdinalIgnoreCase)
                && !text.Contains("ERROR: The system cannot find the file specified", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            // Cannot tell: pretend it exists, which keeps the app from spawning schtasks every minute of every boot.
            return true;
        }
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
        Func<bool>? exists = null,
        Func<string?, bool>? register = null,
        Func<bool>? unregister = null)
    {
        exists ??= Exists;
        register ??= path => Register(path, log);
        unregister ??= () => Unregister(log);

        if (!autoRestartEnabled)
        {
            // Exists() is conservative and answers "present" when schtasks cannot be read, so a machine that never had
            // the task can still reach the delete call. That is harmless - deleting a missing task is reported as
            // success by Run() - whereas skipping the check would leave a stale entry on a machine that did have one.
            if (!exists())
            {
                return true;
            }

            if (!unregister())
            {
                log("Could not remove the auto-restart watchdog task, although auto-restart is switched off in the settings.");
                return false;
            }

            log("Auto-restart watchdog task removed: auto-restart is switched off in the settings.");
            return true;
        }

        if (exists())
        {
            return true;
        }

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

    private static bool Run(string[] arguments, string what, Action<string> log)
    {
        try
        {
            using var process = Start(arguments);
            process.Start();
            // Both streams must be drained or a full buffer can deadlock the wait below.
            var stdout = process.StandardOutput.ReadToEnd();
            var stderr = process.StandardError.ReadToEnd();
            process.WaitForExit(15_000);

            if (process.HasExited && process.ExitCode == 0)
            {
                return true;
            }

            // schtasks writes "cannot find the file" to stdout for a missing task; treat that as done, not as failure.
            var text = $"{stdout}{stderr}".Trim();
            if (text.Contains("cannot find", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            log($"Could not {what} the auto-restart watchdog task ({ExitText(process, text)}).");
            return false;
        }
        catch (Exception ex)
        {
            // No task, no restart: the app behaves exactly as it did before #209, which is a visible outcome.
            log($"Could not {what} the auto-restart watchdog task: {ex.GetType().Name}");
            return false;
        }
    }

    private static string ExitText(Process process, string output)
    {
        var exitCode = process.HasExited
            ? process.ExitCode.ToString(System.Globalization.CultureInfo.InvariantCulture)
            : "still running";
        // Only the exit code and schtasks' own message: the command line is echoed nowhere so a path cannot leak into a
        // log line that support bundles later collect.
        return $"exit {exitCode}, output: {(output.Length > 200 ? output[..200] : output)}";
    }
}
