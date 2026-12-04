using System.Diagnostics;
using Microsoft.Win32;

namespace MAFBot.Desktop;

internal static class Program
{
    internal const string DefaultUrl = "http://127.0.0.1:5288";

    internal static string GetActiveUrlFilePath() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MAFBot",
        "active-url.txt");

    [STAThread]
    private static void Main(string[] args)
    {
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
