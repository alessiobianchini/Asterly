using System.Diagnostics;
using Microsoft.Win32;

namespace MAFBot.Desktop;

internal static class Program
{
    internal const string DefaultUrl = "http://127.0.0.1:5288";

    /// <summary>Held by the tray process only. A keeper run must never take it (see <see cref="TryRunKeeperEntry"/>).</summary>
    internal const string SingleInstanceMutexName = @"Local\MAFBot.Desktop.SingleInstance";

    /// <summary>Held by <c>--watch</c>. Separate from the app's mutex on purpose, but it does need its own guard.</summary>
    internal const string WatchdogMutexName = @"Local\MAFBot.Desktop.Watchdog";

    internal const string WatchArgument = "--watch";

    internal const string UnregisterArgument = "--unregister-watchdog";

    internal static string DataDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MAFBot");

    internal static string GetActiveUrlFilePath() => Path.Combine(DataDir, "active-url.txt");

    internal static string LogFilePath => Path.Combine(DataDir, "logs", "desktop.log");

    /// <summary>
    /// Appends one line to desktop.log. The logger is the last thing that runs when the process is dying, so failures
    /// are swallowed rather than thrown, and no secrets are written: only the message handed in.
    /// </summary>
    internal static void AppendLog(string message)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LogFilePath)!);
            File.AppendAllText(LogFilePath, $"[{DateTimeOffset.UtcNow:O}] {message}{Environment.NewLine}");
        }
        catch
        {
            // A log line must never take the app down or hide the reason it is going down.
        }
    }

    /// <summary>
    /// Acquires a named process lock. Returns false when somebody else owns it; the guard must be disposed when this
    /// process is done with the protected section. Injectable so the startup ordering in <see cref="RunDesktop"/> can
    /// be tested without touching a machine-global mutex that a real tray may be holding.
    /// </summary>
    internal delegate bool TryAcquireLock(string name, out IDisposable? guard);

    internal static bool AcquireProcessLock(string name, out IDisposable? guard)
    {
        var mutex = new Mutex(initiallyOwned: true, name, out var acquired);
        guard = mutex;
        return acquired;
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

        if (!acquire(SingleInstanceMutexName, out var appLock))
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
        Action? unregister = null)
    {
        ArgumentNullException.ThrowIfNull(args);
        acquire ??= AcquireProcessLock;

        if (args.Contains(WatchArgument, StringComparer.OrdinalIgnoreCase))
        {
            // Separate from the app's mutex on purpose: the watcher must never hold SingleInstanceMutexName, but it
            // does need its own guard, because a per-minute task with no overlap check would stack up to 360 live
            // watchers, each able to start the app.
            if (!acquire(WatchdogMutexName, out var watchdogLock))
            {
                // Not ours, so releasing the handle is all this does; Dispose never releases a lock we do not own.
                watchdogLock?.Dispose();
                return KeeperLaunch.DuplicateWatcher;
            }

            using (watchdogLock)
            {
                using var cancellation = new CancellationTokenSource();
                AppDomain.CurrentDomain.ProcessExit += (_, _) => cancellation.Cancel();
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
