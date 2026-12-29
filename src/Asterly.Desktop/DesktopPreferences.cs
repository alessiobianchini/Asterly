namespace Asterly.Desktop;

/// <summary>
/// The preferences this install persists outside the database: sign-in start, the tray notification switch, and the
/// auto-restart flag the settings page owns. Extracted verbatim from <see cref="TrayApplicationContext"/> (#988) so
/// the tray keeps UI wiring only; every key path, value name and failure message below is unchanged.
/// The log sinks and the store are parameters rather than calls to <c>Program.AppendLog</c> and
/// <see cref="Microsoft.Win32.Registry"/> so that a test can exercise these branches without writing into the
/// desktop.log or the HKCU hive of the machine running the suite (#234/#239 precedent, #1010).
/// </summary>
internal static class DesktopPreferences
{
    internal const string StartupRunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    internal const string StartupAppName = "Asterly";
    internal const string LegacyStartupAppName = "MAFBot";
    internal const string SettingsKeyPath = @"Software\Asterly";
    internal const string LegacySettingsKeyPath = @"Software\MAFBot";
    internal const string NotificationsValueName = "DesktopNotifications";

    public static bool AreNotificationsEnabled(IPreferenceStore? store = null)
    {
        foreach (var path in new[] { SettingsKeyPath, LegacySettingsKeyPath })
        {
            if ((store ?? RegistryPreferenceStore.Shared).ReadValue(path, NotificationsValueName) is int value)
            {
                return value != 0;
            }
        }

        return true;
    }

    public static void SetNotificationsEnabled(
        bool enable, Action<string, Exception> logError, IPreferenceStore? store = null)
    {
        try
        {
            (store ?? RegistryPreferenceStore.Shared).WriteNumber(
                SettingsKeyPath, NotificationsValueName, enable ? 1 : 0);
        }
        catch (Exception ex)
        {
            logError("Failed to save the notification setting", ex);
        }
    }

    public static bool IsAutoStartEnabled(IPreferenceStore? store = null)
    {
        var root = store ?? RegistryPreferenceStore.Shared;
        return HasValue(root.ReadValue(StartupRunKeyPath, StartupAppName))
            || HasValue(root.ReadValue(StartupRunKeyPath, LegacyStartupAppName));
    }

    /// <summary>
    /// Issue 433: a build from before the rename registered sign-in start as "MAFBot" and pointed it at MAFBot.exe,
    /// which the installer removes. Re-point the entry at this executable under the new name and drop the old one, so
    /// the user's choice survives the upgrade. A machine that never opted in has no old value and gets nothing.
    /// </summary>
    /// <param name="exePath">This executable; defaults to <see cref="Environment.ProcessPath"/>. Injectable so a test
    /// can exercise the "no path to point at" branch without launching anything (#1010).</param>
    public static void MigrateLegacyAutoStart(Action<string> log, IPreferenceStore? store = null, string? exePath = null)
    {
        var root = store ?? RegistryPreferenceStore.Shared;
        if (!HasValue(root.ReadValue(StartupRunKeyPath, LegacyStartupAppName)))
        {
            return;
        }

        if ((exePath ?? Environment.ProcessPath) is { Length: > 0 } path)
        {
            root.WriteString(StartupRunKeyPath, StartupAppName, $"\"{path}\"");
            root.RemoveValue(StartupRunKeyPath, LegacyStartupAppName);
            log("Moved the sign-in start entry from the name MAFBot to Asterly.");
        }
    }

    /// <param name="keepRegistered">
    /// The scheduled-task half of the opt-in, defaulting to <see cref="WatchdogTask.KeepRegistered"/>. Injectable for
    /// the same reason #234 made it take <c>register</c>/<c>unregister</c>: the real call runs schtasks.exe, which
    /// would change the watchdog task of the machine running the suite.
    /// </param>
    /// <param name="unregister">Task removal, defaulting to <see cref="WatchdogTask.Unregister"/>.</param>
    public static void ToggleAutoStart(
        bool enable,
        Action<string> log,
        Action<string, Exception> logError,
        IPreferenceStore? store = null,
        string? exePath = null,
        bool? autoRestartEnabled = null,
        Func<string?, bool>? keepRegistered = null,
        Func<bool>? unregister = null)
    {
        var root = store ?? RegistryPreferenceStore.Shared;
        exePath ??= Environment.ProcessPath;
        try
        {
            if (enable)
            {
                if (!string.IsNullOrWhiteSpace(exePath))
                {
                    root.WriteString(StartupRunKeyPath, StartupAppName, $"\"{exePath}\"");
                }

                // Issue #209: the keeper is registered here, not silently on first launch, so it stays behind the same
                // explicit opt-in as the logon entry. A watcher that runs for a user who asked for neither would be an
                // unannounced persistence mechanism.
                // #234: through KeepRegistered rather than Register, because ticking the logon box while the settings
                // switch auto-restart off would otherwise install a per-minute task whose every firing decides to do
                // nothing. The Run key still decides whether this machine may have persistence at all.
                if (keepRegistered is { } injected)
                {
                    injected(exePath);
                }
                else
                {
                    WatchdogTask.KeepRegistered(exePath, autoRestartEnabled ?? AutoRestartsEnabled(log), log);
                }
            }
            else
            {
                root.RemoveValue(StartupRunKeyPath, StartupAppName);
                root.RemoveValue(StartupRunKeyPath, LegacyStartupAppName);
                if (unregister is { } injected)
                {
                    injected();
                }
                else
                {
                    WatchdogTask.Unregister(log);
                }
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
    /// <param name="log">
    /// Where a settings file this install could not parse is reported. Required (#1010 review of #1009): it used to
    /// call <c>Program.AppendLog</c> directly, so exercising the fail-open branch meant appending to the desktop.log
    /// of whoever ran the suite.
    /// </param>
    /// <param name="dataDir">The directory holding <c>appsettings.user.json</c>; defaults to this install's.</param>
    public static bool AutoRestartsEnabled(Action<string> log, string? dataDir = null) =>
        RestartSupervisor.WillRestartAnything(RestartSupervisor.ReadOptions(dataDir ?? Program.DataDir, log));

    private static bool HasValue(object? value) => value is string text && !string.IsNullOrWhiteSpace(text);
}
