using System.Diagnostics;
using Microsoft.Win32;

namespace MAFBot.Desktop;

internal static class Program
{
    internal const string DefaultUrl = "http://127.0.0.1:5288";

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

        // Issue #209 part 2: keeper entry points. Both must stay ABOVE the single-instance mutex: a watcher that
        // acquired it would make every launch by the user open a browser window and exit, and the task could then
        // never tell a healthy tray from a wedged one.
        if (args.Contains("--watch", StringComparer.OrdinalIgnoreCase))
        {
            // Separate from the app's mutex on purpose: the watcher must never hold Local\MAFBot.Desktop.SingleInstance,
            // but it does need its own guard, because a per-minute task with no overlap check would stack up to 360
            // live watchers, each able to start the app.
            using var watchdogMutex = new Mutex(initiallyOwned: true, @"Local\MAFBot.Desktop.Watchdog", out var isOnlyWatchdog);
            if (!isOnlyWatchdog)
            {
                return;
            }

            using var cancellation = new CancellationTokenSource();
            AppDomain.CurrentDomain.ProcessExit += (_, _) => cancellation.Cancel();
            RestartSupervisor.RunWatchAsync(cancellation.Token).GetAwaiter().GetResult();
            return;
        }

        if (args.Contains("--unregister-watchdog", StringComparer.OrdinalIgnoreCase))
        {
            // The uninstaller runs this: an orphaned task pointing at a deleted exe is both a failure on every minute
            // and a stale persistence entry, so removal has to be reachable without the tray. Exit code 0 either way -
            // a machine that never had the task is not an uninstall failure.
            WatchdogTask.Unregister();
            return;
        }

        using var singleInstanceMutex = new Mutex(initiallyOwned: true, @"Local\MAFBot.Desktop.SingleInstance", out var isFirstInstance);
        if (!isFirstInstance)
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
            return;
        }

        ApplicationConfiguration.Initialize();
        Application.Run(new TrayApplicationContext(args));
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
