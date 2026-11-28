using System.Diagnostics;

namespace MAFBot.Desktop;

internal static class Program
{
    internal const string DefaultUrl = "http://127.0.0.1:5288";

    [STAThread]
    private static void Main(string[] args)
    {
        using var singleInstanceMutex = new Mutex(initiallyOwned: true, @"Local\MAFBot.Desktop.SingleInstance", out var isFirstInstance);
        if (!isFirstInstance)
        {
            OpenBrowser(DefaultUrl);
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
