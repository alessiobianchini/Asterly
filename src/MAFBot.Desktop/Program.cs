using System.Diagnostics;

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
