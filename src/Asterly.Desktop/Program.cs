using System.Diagnostics;
using Microsoft.Win32;

namespace Asterly.Desktop;

internal static class Program
{
    internal const string DefaultUrl = "http://127.0.0.1:5288";

    /// <summary>Held by the tray process only. A keeper run must never take it (see <see cref="TryRunKeeperEntry"/>).</summary>
    internal const string SingleInstanceMutexName = @"Local\Asterly.Desktop.SingleInstance";

    /// <summary>Name used before the rename (issue 433). A new build also takes it, so an old build still running, or started later, sees the app as taken.</summary>
    internal const string LegacySingleInstanceMutexName = @"Local\MAFBot.Desktop.SingleInstance";

    /// <summary>Held by <c>--watch</c>. Separate from the app's mutex on purpose, but it does need its own guard.</summary>
    internal const string WatchdogMutexName = @"Local\Asterly.Desktop.Watchdog";

    /// <summary>Name used before the rename (issue 433), taken together with <see cref="WatchdogMutexName"/>.</summary>
    internal const string LegacyWatchdogMutexName = @"Local\MAFBot.Desktop.Watchdog";

    /// <summary>
    /// Published by Setup while it replaces the executable, in the session that started it. One of the two names in
    /// <c>SetupMutex</c> in <c>installer/Asterly.iss</c>; a test pins the script entry to these constants so a drifted
    /// name cannot leave the #1041 guard inert with every test green. Read by <see cref="SetupGuard.IsRunning"/>.
    /// </summary>
    internal const string SetupMutexName = "Asterly.Setup";

    /// <summary>
    /// The same name in the global namespace, where a Setup started by a deployment service as SYSTEM lands. The
    /// app-wide mutex above is session-local by nature and would be invisible to that install.
    /// </summary>
    internal const string GlobalSetupMutexName = @"Global\Asterly.Setup";

    internal const string WatchArgument = "--watch";

    internal const string UnregisterArgument = "--unregister-watchdog";

    internal static string DataDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MAFBot");

    internal static string GetActiveUrlFilePath() => Path.Combine(DataDir, "active-url.txt");

    /// <summary>
    /// Port the last launch actually served on, read before the web host exists and written after it starts (#960).
    /// Beside <see cref="GetActiveUrlFilePath"/> rather than in the database: the value is needed to choose the URL,
    /// which happens long before any connection string.
    /// </summary>
    internal static string GetRememberedPortFilePath() => Path.Combine(DataDir, "preferred-port.txt");

    internal static string LogFilePath => Path.Combine(DataDir, "logs", "desktop.log");

    /// <summary>
    /// The documented bound of #239: no single log file grows past this, and one previous generation is kept beside it
    /// as <c>desktop.log.1</c>. Worst case on disk is therefore twice this, which is the whole point - the file is how
    /// support proves whether the scheduled task exists (#235), and an unbounded one eventually stops being readable.
    /// </summary>
    internal const long MaxLogBytes = 1024 * 1024;

    /// <summary>Appends one line to the real desktop.log. See <see cref="AppendToLog"/> for the bound.</summary>
    internal static void AppendLog(string message) => AppendToLog(LogFilePath, message);

    /// <summary>Logs an error with its full stack through the capped writer, never around it (issue 301).</summary>
    internal static void AppendError(string path, string message, Exception ex, long maxBytes = MaxLogBytes) =>
        AppendToLog(path, $"{message}: {ex}", maxBytes);

    /// <summary>
    /// The one line a WinForms UI-thread exception leaves in desktop.log (issue 301). Without a handler WinForms only
    /// showed its Continue/Quit dialog and support saw nothing. The sink is injected so a test never writes the real log.
    /// </summary>
    internal static void LogUiThreadException(Exception ex, Action<string> sink) =>
        sink($"Unhandled UI thread exception ({ex.GetType().Name}): {ex}");

    /// <summary>
    /// Appends one line to <paramref name="path"/>, rolling it aside first when it is over <paramref name="maxBytes"/>.
    /// The logger is the last thing that runs when a process is dying, so failures are swallowed rather than thrown, and
    /// no secrets are written: only the message handed in.
    /// The path is a parameter rather than <see cref="LogFilePath"/> on purpose (#239): the cap has to be testable, and a
    /// test that exercised it through the production path would write into the profile of whoever ran the suite - the
    /// exact pollution #234 closed by making every sink an injected <see cref="Action{T}"/>.
    /// </summary>
    internal static void AppendToLog(string path, string message, long maxBytes = MaxLogBytes)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (File.Exists(path) && new FileInfo(path).Length > maxBytes)
            {
                Roll(path);
            }

            File.AppendAllText(path, $"[{DateTimeOffset.UtcNow:O}] {message}{Environment.NewLine}");
        }
        catch
        {
            // A log line must never take the app down or hide the reason it is going down.
        }
    }

    /// <summary>
    /// Moves the over-limit file to <c>desktop.log.1</c>, replacing whatever is already there. Overwriting is what makes
    /// this work on the third cap crossing and beyond: a rename that failed because the archive existed would leave the
    /// live file growing forever, which is the bug #239 exists to close. A roll that cannot run at all is swallowed and
    /// the line is appended anyway - losing the one line that proves registration is worse than a file over its limit.
    /// </summary>
    private static void Roll(string path)
    {
        try
        {
            File.Move(path, path + ".1", overwrite: true);
        }
        catch
        {
            // Housekeeping only. The line this call was asked to write still gets written.
        }
    }

    /// <summary>
    /// Acquires a named process lock. Returns false when somebody else owns it; the guard must be disposed when this
    /// process is done with the protected section. Injectable so the startup ordering in <see cref="RunDesktop"/> can
    /// be tested without touching a machine-global mutex that a real tray may be holding.
    /// </summary>
    internal delegate bool TryAcquireLock(string name, out IDisposable? guard);

    /// <summary>
    /// Binds a callback to the process-exit event and hands back the handle that unbinds it. Injectable for exactly one
    /// reason (#628): the bug lives in the ordering between this binding and the keeper's own <c>CancellationTokenSource</c>,
    /// and no test can raise <c>AppDomain.ProcessExit</c> on demand. Production uses the real event.
    /// </summary>
    internal delegate IDisposable BindProcessExit(Action onExit);

    // internal, not private, for exactly one caller: ProcessExitProbe in Asterly.Desktop.Tests runs this at a real
    // process exit, which is the only way to prove the += and -= below are paired (#637).
    internal static IDisposable BindProcessExitReal(Action onExit)
    {
        var handler = new EventHandler((_, _) => onExit());
        AppDomain.CurrentDomain.ProcessExit += handler;
        return new ProcessExitBinding(handler);
    }

    private sealed class ProcessExitBinding(EventHandler handler) : IDisposable
    {
        public void Dispose() => AppDomain.CurrentDomain.ProcessExit -= handler;
    }

    internal static bool AcquireProcessLock(string name, out IDisposable? guard)
    {
        var mutex = new Mutex(initiallyOwned: true, name, out var acquired);
        guard = mutex;
        return acquired;
    }

    /// <summary>
    /// Takes the current name and the pre-rename one. Either being held means another copy runs, old or new, so the two
    /// generations can never run side by side during an upgrade. Nothing stays held when the answer is no.
    /// </summary>
    internal static bool AcquireWithLegacy(TryAcquireLock acquire, string name, string legacyName, out IDisposable? guard)
    {
        if (!acquire(name, out var current))
        {
            guard = current;
            return false;
        }

        if (!acquire(legacyName, out var legacy))
        {
            legacy?.Dispose();
            current?.Dispose();
            guard = null;
            return false;
        }

        guard = new CompositeGuard(current, legacy);
        return true;
    }

    private sealed class CompositeGuard(IDisposable? first, IDisposable? second) : IDisposable
    {
        public void Dispose()
        {
            second?.Dispose();
            first?.Dispose();
        }
    }

    [STAThread]
    private static void Main(string[] args)
    {
        // Issue #209: the process once vanished with nothing in any log. These three handlers are the difference
        // between "it stopped" and "it stopped because …"; the tray still records a normal-shutdown line itself.
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            AppendLog($"Unhandled exception ({e.ExceptionObject?.GetType().Name ?? "unknown"}): {e.ExceptionObject}");
        TaskScheduler.UnobservedTaskException += (_, e) =>
            AppendLog($"Unobserved task exception: {e.Exception}");
        AppDomain.CurrentDomain.ProcessExit += (_, _) => AppendLog("Process exit");
        // Issue 301: route UI-thread exceptions to the log instead of only WinForms' Continue/Quit dialog. Must be set
        // before any control exists.
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => LogUiThreadException(e.Exception, AppendLog);

        RunDesktop(args, runTray: () =>
        {
            ApplicationConfiguration.Initialize();
            Application.Run(new TrayApplicationContext(args));
        });
    }

    /// <summary>
    /// The whole startup decision, in one order that <see cref="KeeperLaunchTests"/> can assert: keeper arguments first
    /// and exclusively, the single-instance lock second. A watcher that reached the app mutex would make every launch
    /// by the user open a browser window and exit, and the scheduled task could then never tell a healthy tray from a
    /// wedged one - which is bug #209 wearing the shape of a feature.
    /// </summary>
    internal static void RunDesktop(
        string[] args,
        Action runTray,
        TryAcquireLock? acquire = null,
        Action? showExistingWindow = null,
        Action<CancellationToken>? watch = null,
        Action? unregister = null)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(runTray);
        acquire ??= AcquireProcessLock;

        if (TryRunKeeperEntry(args, acquire, watch, unregister) != KeeperLaunch.None)
        {
            return;
        }

        if (!AcquireWithLegacy(acquire, SingleInstanceMutexName, LegacySingleInstanceMutexName, out var appLock))
        {
            appLock?.Dispose();
            (showExistingWindow ?? OpenExistingInstance)();
            return;
        }

        using (appLock)
        {
            runTray();
        }
    }

    /// <summary>Second instance: bring the run that is already up to the front instead of starting a second tray.</summary>
    internal static void OpenExistingInstance()
    {
        var url = DefaultUrl;
        try
        {
            var path = GetActiveUrlFilePath();
            if (File.Exists(path))
            {
                var active = File.ReadAllText(path).Trim();
                if (!string.IsNullOrWhiteSpace(active)) url = active;
            }
        }
        catch
        {
            // Fallback to DefaultUrl.
        }

        OpenBrowser(url);
    }

    /// <summary>
    /// Opens <paramref name="url"/> in a chromeless app window (Edge, else Chrome, with <c>--app=</c>);
    /// falls back to the default browser when neither is installed.
    /// </summary>
    internal static void OpenAsApp(string url)
    {
        foreach (var exe in new[] { "msedge.exe", "chrome.exe" })
        {
            if (FindInstalledApp(exe) is not { } path)
            {
                continue;
            }

            try
            {
                Process.Start(new ProcessStartInfo(path) { ArgumentList = { $"--app={url}" } });
                return;
            }
            catch
            {
                // Try the next browser.
            }
        }

        OpenBrowser(url);
    }

    /// <summary>Which of the three launches <see cref="TryRunKeeperEntry"/> recognised.</summary>
    internal enum KeeperLaunch
    {
        /// <summary>No keeper argument: this is a normal tray launch, so the caller must take the app mutex.</summary>
        None,

        /// <summary><c>--watch</c>, and another watcher already owns the guard, so this one did nothing.</summary>
        DuplicateWatcher,

        /// <summary><c>--watch</c>, evaluated until the token or the bounded run window ended.</summary>
        Watch,

        /// <summary><c>--unregister-watchdog</c>, as run by the uninstaller.</summary>
        Unregister,
    }

    /// <summary>
    /// The keeper branch of startup, kept out of <see cref="Main"/> so its ordering against the single-instance lock is
    /// testable. <paramref name="acquire"/> is injectable for exactly that reason: a test asserts which names this run
    /// asked for, and no test ever contends with a watcher or tray that really exists on the machine running it.
    /// </summary>
    internal static KeeperLaunch TryRunKeeperEntry(
        string[] args,
        TryAcquireLock? acquire = null,
        Action<CancellationToken>? watch = null,
        Action? unregister = null,
        BindProcessExit? bindExit = null)
    {
        ArgumentNullException.ThrowIfNull(args);
        acquire ??= AcquireProcessLock;

        if (args.Contains(WatchArgument, StringComparer.OrdinalIgnoreCase))
        {
            // Separate from the app's mutex on purpose: the watcher must never hold SingleInstanceMutexName, but it
            // does need its own guard, because a per-minute task with no overlap check would stack up to 360 live
            // watchers, each able to start the app.
            if (!AcquireWithLegacy(acquire, WatchdogMutexName, LegacyWatchdogMutexName, out var watchdogLock))
            {
                // Not ours, so releasing the handle is all this does; Dispose never releases a lock we do not own.
                watchdogLock?.Dispose();
                return KeeperLaunch.DuplicateWatcher;
            }

            using (watchdogLock)
            {
                using var cancellation = new CancellationTokenSource();
                // #628: declared after the source it cancels, because a using block disposes in reverse order - so the
                // exit handler is unbound before the source is disposed and a late ProcessExit can no longer Cancel()
                // something already gone, which is what put ObjectDisposedException in desktop.log.
                using var exitBinding = (bindExit ?? BindProcessExitReal)(cancellation.Cancel);
                (watch ?? (token => RestartSupervisor.RunWatchAsync(token).GetAwaiter().GetResult()))(cancellation.Token);
            }

            return KeeperLaunch.Watch;
        }

        if (args.Contains(UnregisterArgument, StringComparer.OrdinalIgnoreCase))
        {
            // The uninstaller runs this: an orphaned task pointing at a deleted exe is both a failure on every minute
            // and a stale persistence entry, so removal has to be reachable without the tray. Exit code 0 either way -
            // a machine that never had the task is not an uninstall failure.
            (unregister ?? (() => WatchdogTask.Unregister(Program.AppendLog)))();
            return KeeperLaunch.Unregister;
        }

        return KeeperLaunch.None;
    }

    private static string? FindInstalledApp(string exe)
    {
        foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            using var key = hive.OpenSubKey($@"Software\Microsoft\Windows\CurrentVersion\App Paths\{exe}");
            if (key?.GetValue(null) is string path && File.Exists(path.Trim('"')))
            {
                return path.Trim('"');
            }
        }

        return null;
    }

    internal static void OpenBrowser(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch
        {
            // Ignore browser launch errors when headless or restricted.
        }
    }
}
