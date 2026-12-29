using Microsoft.Win32;

namespace Asterly.Desktop;

/// <summary>
/// The preferences this install persists outside the database: sign-in start, the tray notification switch, and the
/// auto-restart flag the settings page owns. Extracted verbatim from <see cref="TrayApplicationContext"/> (#988) so
/// the tray keeps UI wiring only; every key path, value name and failure message below is unchanged.
/// The log sinks are parameters rather than calls to <c>Program.AppendLog</c> so that a later test can exercise these
/// branches without writing into the desktop.log of the machine running the suite (#234/#239 precedent).
/// </summary>
internal static class DesktopPreferences
{
    private const string StartupRunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string StartupAppName = "Asterly";
    private const string LegacyStartupAppName = "MAFBot";
    private const string SettingsKeyPath = @"Software\Asterly";
    private const string LegacySettingsKeyPath = @"Software\MAFBot";
    private const string NotificationsValueName = "DesktopNotifications";

    public static bool AreNotificationsEnabled()
    {
        foreach (var path in new[] { SettingsKeyPath, LegacySettingsKeyPath })
        {
            using var key = Registry.CurrentUser.OpenSubKey(path, writable: false);
            if (key?.GetValue(NotificationsValueName) is int value)
            {
                return value != 0;
            }
        }

        return true;
    }

    public static void SetNotificationsEnabled(bool enable, Action<string, Exception> logError)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(SettingsKeyPath);
            key.SetValue(NotificationsValueName, enable ? 1 : 0, RegistryValueKind.DWord);
        }
        catch (Exception ex)
        {
            logError("Failed to save the notification setting", ex);
        }
    }

    public static bool IsAutoStartEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(StartupRunKeyPath, writable: false);
        return HasValue(key, StartupAppName) || HasValue(key, LegacyStartupAppName);
    }

    /// <summary>
    /// Issue 433: a build from before the rename registered sign-in start as "MAFBot" and pointed it at MAFBot.exe,
    /// which the installer removes. Re-point the entry at this executable under the new name and drop the old one, so
    /// the user's choice survives the upgrade. A machine that never opted in has no old value and gets nothing.
    /// </summary>
    public static void MigrateLegacyAutoStart(Action<string> log)
    {
        using var key = Registry.CurrentUser.OpenSubKey(StartupRunKeyPath, writable: true);
        if (!HasValue(key, LegacyStartupAppName))
        {
            return;
        }

        if (Environment.ProcessPath is { Length: > 0 } exePath)
        {
            key!.SetValue(StartupAppName, $"\"{exePath}\"");
            key.DeleteValue(LegacyStartupAppName, throwOnMissingValue: false);
            log("Moved the sign-in start entry from the name MAFBot to Asterly.");
        }
    }

    public static void ToggleAutoStart(bool enable, Action<string> log, Action<string, Exception> logError)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(StartupRunKeyPath, writable: true)
                ?? Registry.CurrentUser.CreateSubKey(StartupRunKeyPath);

            if (enable)
            {
                var exePath = Environment.ProcessPath;
                if (!string.IsNullOrWhiteSpace(exePath))
                {
                    key.SetValue(StartupAppName, $"\"{exePath}\"");
                }

                // Issue #209: the keeper is registered here, not silently on first launch, so it stays behind the same
                // explicit opt-in as the logon entry. A watcher that runs for a user who asked for neither would be an
                // unannounced persistence mechanism.
                // #234: through KeepRegistered rather than Register, because ticking the logon box while the settings
                // switch auto-restart off would otherwise install a per-minute task whose every firing decides to do
                // nothing. The Run key still decides whether this machine may have persistence at all.
                WatchdogTask.KeepRegistered(exePath, AutoRestartsEnabled(), log);
            }
            else
            {
                key.DeleteValue(StartupAppName, throwOnMissingValue: false);
                key.DeleteValue(LegacyStartupAppName, throwOnMissingValue: false);
                WatchdogTask.Unregister(log);
            }
        }
        catch (Exception ex)
        {
            logError("Failed to update auto-start registry key", ex);
        }
    }

    /// <summary>
    /// What <c>Resilience:AutoRestart</c> says about this install, read from the same file the watcher reads so the two
    /// halves of the feature cannot disagree (#234). Unreadable settings answer "restarts are on", matching
    /// <see cref="RestartSupervisor.ReadOptions"/>: a file this app cannot parse must not silently delete the
    /// persistence that keeps it alive.
    /// </summary>
    public static bool AutoRestartsEnabled() =>
        RestartSupervisor.WillRestartAnything(RestartSupervisor.ReadOptions(Program.DataDir, Program.AppendLog));

    private static bool HasValue(Microsoft.Win32.RegistryKey? key, string name) =>
        key?.GetValue(name) is string value && !string.IsNullOrWhiteSpace(value);
}
