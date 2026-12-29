namespace Asterly.Desktop.Tests;

/// <summary>
/// Issue #1010: the first tests for the <see cref="DesktopPreferences"/> seam extracted from the tray in #988. The
/// registry sits behind <see cref="IPreferenceStore"/>, so every branch below - the legacy-key fallback, the #433
/// sign-in-start migration, the #209/#234 watchdog half of the toggle - runs against an in-process fake. Nothing here
/// opens <c>Registry.CurrentUser</c> or calls schtasks.exe: the machine running the suite keeps its own HKCU hive and
/// its scheduled tasks untouched, and the restart settings are read from a temp directory, not <c>Program.DataDir</c>.
/// </summary>
public sealed class DesktopPreferencesTests : IDisposable
{
    /// <summary>Sink for tests that do not assert on the lines, so a unit run never appends to the desktop.log.</summary>
    private static void NullLog(string _)
    {
    }

    private static void NullErrorLog(string _, Exception ex)
    {
    }

    private readonly string _dataDir = Directory.CreateTempSubdirectory("asterly-preferences-tests-").FullName;

    public void Dispose() => Directory.Delete(_dataDir, recursive: true);

    /// <summary>The exact key and value names the tray used before #988. Pinned because #1009 promised a pure move.</summary>
    [Fact]
    public void TheKeyAndValueNamesAreUnchanged()
    {
        Assert.Equal(@"Software\Microsoft\Windows\CurrentVersion\Run", DesktopPreferences.StartupRunKeyPath);
        Assert.Equal("Asterly", DesktopPreferences.StartupAppName);
        Assert.Equal("MAFBot", DesktopPreferences.LegacyStartupAppName);
        Assert.Equal(@"Software\Asterly", DesktopPreferences.SettingsKeyPath);
        Assert.Equal(@"Software\MAFBot", DesktopPreferences.LegacySettingsKeyPath);
        Assert.Equal("DesktopNotifications", DesktopPreferences.NotificationsValueName);
    }

    [Fact]
    public void NotificationsAreOnWhenNothingIsStoredYet()
    {
        var store = new FakePreferenceStore();

        Assert.True(DesktopPreferences.AreNotificationsEnabled(store));
        Assert.Empty(store.Writes);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(2, true)]
    public void TheNotificationSwitchIsReadFromTheCurrentKey(int stored, bool expected)
    {
        var store = new FakePreferenceStore();
        store.Numbers[(DesktopPreferences.SettingsKeyPath, DesktopPreferences.NotificationsValueName)] = stored;

        Assert.Equal(expected, DesktopPreferences.AreNotificationsEnabled(store));
    }

    /// <summary>
    /// The rename fallback: an install upgraded from MAFBot has its choice under <c>Software\MAFBot</c> and none under
    /// <c>Software\Asterly</c>. Without the second probe the tray would silently switch notifications back on.
    /// </summary>
    [Fact]
    public void ALegacyInstallReadsTheLegacyKey()
    {
        var store = new FakePreferenceStore();
        store.Numbers[(DesktopPreferences.LegacySettingsKeyPath, DesktopPreferences.NotificationsValueName)] = 0;

        Assert.False(DesktopPreferences.AreNotificationsEnabled(store));
    }

    [Fact]
    public void TheCurrentKeyWinsOverTheLegacyOne()
    {
        var store = new FakePreferenceStore();
        store.Numbers[(DesktopPreferences.LegacySettingsKeyPath, DesktopPreferences.NotificationsValueName)] = 0;
        store.Numbers[(DesktopPreferences.SettingsKeyPath, DesktopPreferences.NotificationsValueName)] = 1;

        Assert.True(DesktopPreferences.AreNotificationsEnabled(store));
    }

    /// <summary>A leftover that is not a DWORD (a string written by hand) must not throw out of the tray constructor.</summary>
    [Fact]
    public void ANonNumericValueIsIgnored()
    {
        var store = new FakePreferenceStore();
        store.Strings[(DesktopPreferences.SettingsKeyPath, DesktopPreferences.NotificationsValueName)] = "yes";

        Assert.True(DesktopPreferences.AreNotificationsEnabled(store));
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public void SavingTheNotificationSwitchWritesOneDwordUnderTheCurrentKey(bool enable, int expected)
    {
        var store = new FakePreferenceStore();

        DesktopPreferences.SetNotificationsEnabled(enable, NullErrorLog, store);

        Assert.Equal(
            [(DesktopPreferences.SettingsKeyPath, DesktopPreferences.NotificationsValueName, expected)],
            store.Writes.Select(w => (w.Key, w.ValueName, w.Number!.Value)));
    }

    [Fact]
    public void AFailingNotificationWriteIsLoggedAndNotThrown()
    {
        var failure = new IOException("access denied");
        var store = new FakePreferenceStore { ThrowOnWrite = failure };
        var logged = new List<string>();
        var seen = new List<Exception>();

        DesktopPreferences.SetNotificationsEnabled(true, (m, e) =>
        {
            logged.Add(m);
            seen.Add(e);
        }, store);

        Assert.Equal(["Failed to save the notification setting"], logged);
        Assert.Equal([failure], seen);
    }

    [Fact]
    public void AutoStartIsOnWhenTheCurrentRunEntryHasAPath()
    {
        var store = new FakePreferenceStore();
        store.Strings[(DesktopPreferences.StartupRunKeyPath, DesktopPreferences.StartupAppName)] =
            @"C:\Asterly\Asterly.exe";

        Assert.True(DesktopPreferences.IsAutoStartEnabled(store));
    }

    /// <summary>#433: a pre-rename machine still starts at sign-in, so the checkbox must not read as "off".</summary>
    [Fact]
    public void AutoStartIsOnWhenOnlyTheLegacyEntryExists()
    {
        var store = new FakePreferenceStore();
        store.Strings[(DesktopPreferences.StartupRunKeyPath, DesktopPreferences.LegacyStartupAppName)] =
            @"C:\Program Files\MAFBot\MAFBot.exe";

        Assert.True(DesktopPreferences.IsAutoStartEnabled(store));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void AnEmptyOrMissingRunEntryIsOff(string? value)
    {
        var store = new FakePreferenceStore();
        if (value is not null)
        {
            store.Strings[(DesktopPreferences.StartupRunKeyPath, DesktopPreferences.StartupAppName)] = value;
        }

        Assert.False(DesktopPreferences.IsAutoStartEnabled(store));
    }

    /// <summary>The migration must be a no-op for the majority of machines: nobody opted in, nobody gets a Run key.</summary>
    [Fact]
    public void TheLegacyMigrationDoesNothingWithoutALegacyEntry()
    {
        var store = new FakePreferenceStore();
        var logged = new List<string>();

        DesktopPreferences.MigrateLegacyAutoStart(logged.Add, store, @"C:\Asterly\Asterly.exe");

        Assert.Empty(logged);
        Assert.Empty(store.Writes);
        Assert.Empty(store.Removals);
    }

    [Fact]
    public void TheLegacyMigrationRePointsTheEntryAndDropsTheOldName()
    {
        var store = new FakePreferenceStore();
        store.Strings[(DesktopPreferences.StartupRunKeyPath, DesktopPreferences.LegacyStartupAppName)] =
            @"C:\Program Files\MAFBot\MAFBot.exe";
        var logged = new List<string>();

        DesktopPreferences.MigrateLegacyAutoStart(logged.Add, store, @"C:\Asterly\Asterly.exe");

        Assert.Equal(@"""C:\Asterly\Asterly.exe""",
            store.Strings[(DesktopPreferences.StartupRunKeyPath, DesktopPreferences.StartupAppName)]);
        Assert.Equal([DesktopPreferences.LegacyStartupAppName], store.Removals);
        Assert.Equal(["Moved the sign-in start entry from the name MAFBot to Asterly."], logged);
    }

    /// <summary>
    /// The branch the extraction could not reach before #1010: with no executable path the entry is left alone, because
    /// a Run key pointing at nothing would break sign-in start instead of repairing it.
    /// </summary>
    [Fact]
    public void TheLegacyMigrationWritesNothingWithoutAnExecutablePath()
    {
        var store = new FakePreferenceStore();
        store.Strings[(DesktopPreferences.StartupRunKeyPath, DesktopPreferences.LegacyStartupAppName)] = "old";
        var logged = new List<string>();

        DesktopPreferences.MigrateLegacyAutoStart(logged.Add, store, exePath: "");

        Assert.Empty(logged);
        Assert.Empty(store.Writes);
        Assert.Empty(store.Removals);
    }

    [Fact]
    public void EnablingAutoStartWritesTheRunEntryAndRegistersTheKeeper()
    {
        var store = new FakePreferenceStore();
        var keepRegisteredWith = new List<string?>();

        DesktopPreferences.ToggleAutoStart(
            enable: true, NullLog, NullErrorLog, store,
            exePath: @"C:\Asterly\Asterly.exe",
            keepRegistered: path =>
            {
                keepRegisteredWith.Add(path);
                return true;
            });

        Assert.Equal([@"C:\Asterly\Asterly.exe"], keepRegisteredWith);
        Assert.Equal(@"""C:\Asterly\Asterly.exe""",
            store.Strings[(DesktopPreferences.StartupRunKeyPath, DesktopPreferences.StartupAppName)]);
        Assert.Empty(store.Removals);
    }

    /// <summary>#209: an install that cannot name its own executable must not write a Run key pointing nowhere.</summary>
    [Fact]
    public void EnablingAutoStartWithNoExecutablePathWritesNoRunEntry()
    {
        var store = new FakePreferenceStore();

        DesktopPreferences.ToggleAutoStart(
            enable: true, NullLog, NullErrorLog, store, exePath: "", keepRegistered: _ => false);

        Assert.Empty(store.Writes);
    }

    [Fact]
    public void DisablingAutoStartRemovesBothNamesAndTheTask()
    {
        var store = new FakePreferenceStore();
        var taskRemoved = 0;

        DesktopPreferences.ToggleAutoStart(
            enable: false, NullLog, NullErrorLog, store,
            unregister: () =>
            {
                taskRemoved++;
                return true;
            });

        Assert.Equal(
            [DesktopPreferences.StartupAppName, DesktopPreferences.LegacyStartupAppName],
            store.Removals);
        Assert.Equal(1, taskRemoved);
        Assert.DoesNotContain(store.Writes, w => w.Key == DesktopPreferences.StartupRunKeyPath);
    }

    [Fact]
    public void AFailingAutoStartWriteIsLoggedAndNotThrown()
    {
        var store = new FakePreferenceStore { ThrowOnWrite = new UnauthorizedAccessException() };
        var logged = new List<string>();
        var seen = new List<Exception>();

        DesktopPreferences.ToggleAutoStart(
            enable: true, NullLog, (m, e) =>
            {
                logged.Add(m);
                seen.Add(e);
            }, store, exePath: @"C:\Asterly\Asterly.exe", keepRegistered: _ =>
            {
                Assert.Fail("The keeper must not be registered when the Run key could not be written.");
                return false;
            });

        Assert.Equal(["Failed to update auto-start registry key"], logged);
        Assert.IsType<UnauthorizedAccessException>(Assert.Single(seen));
    }

    [Fact]
    public void AutoRestartsDefaultToOnWhenThereIsNoSettingsFile()
    {
        Assert.True(DesktopPreferences.AutoRestartsEnabled(NullLog, _dataDir));
    }

    [Theory]
    [InlineData("""{"Resilience":{"AutoRestart":{"Enabled":false}}}""", false)]
    [InlineData("""{"Resilience":{"AutoRestart":{"MaxRestarts":0}}}""", false)]
    [InlineData("""{"Resilience":{"AutoRestart":{"Enabled":true,"MaxRestarts":3}}}""", true)]
    public void AutoRestartsFollowsTheSettingsFile(string json, bool expected)
    {
        WriteSettings(json);

        Assert.Equal(expected, DesktopPreferences.AutoRestartsEnabled(NullLog, _dataDir));
    }

    /// <summary>
    /// The fail-open #1009 review flagged: an unreadable settings file answers "restart", and that answer is only safe
    /// because it is logged. The sink is required (#1010) so reaching this branch no longer writes to the machine's own
    /// desktop.log, and the file lives in a temp directory rather than <c>Program.DataDir</c>.
    /// </summary>
    [Fact]
    public void UnreadableSettingsFailOpenAndSaySoInTheInjectedLog()
    {
        WriteSettings("{ not json");
        var logged = new List<string>();

        Assert.True(DesktopPreferences.AutoRestartsEnabled(logged.Add, _dataDir));
        Assert.StartsWith("Could not read the restart settings, using defaults: ", Assert.Single(logged));
    }

    /// <summary>Both halves of the feature must read the same file and reach the same answer (#234).</summary>
    [Fact]
    public void AutoRestartsAgreesWithTheSupervisorAboutTheSameFile()
    {
        WriteSettings("""{"Resilience":{"AutoRestart":{"Enabled":true,"MaxRestarts":0}}}""");

        Assert.False(DesktopPreferences.AutoRestartsEnabled(NullLog, _dataDir));
        Assert.Equal(
            RestartSupervisor.WillRestartAnything(RestartSupervisor.ReadOptions(_dataDir, NullLog)),
            DesktopPreferences.AutoRestartsEnabled(NullLog, _dataDir));
    }

    private void WriteSettings(string json) =>
        File.WriteAllText(Path.Combine(_dataDir, "appsettings.user.json"), json);

    /// <summary>
    /// The in-process stand-in for HKCU. Reads come from two dictionaries and every mutation is recorded, so a test can
    /// assert what the seam would have done to the real registry.
    /// </summary>
    private sealed class FakePreferenceStore : IPreferenceStore
    {
        public Dictionary<(string Key, string ValueName), int> Numbers { get; } = [];
        public Dictionary<(string Key, string ValueName), string> Strings { get; } = [];
        public List<(string Key, string ValueName, int? Number, string? Text)> Writes { get; } = [];
        public List<string> Removals { get; } = [];

        /// <summary>When set, every write throws it - standing in for a denied or locked key.</summary>
        public Exception? ThrowOnWrite { get; init; }

        public object? ReadValue(string keyPath, string valueName)
        {
            if (Strings.TryGetValue((keyPath, valueName), out var text))
            {
                return text;
            }

            return Numbers.TryGetValue((keyPath, valueName), out var number) ? number : null;
        }

        public void WriteNumber(string keyPath, string valueName, int value)
        {
            if (ThrowOnWrite is { } failure)
            {
                throw failure;
            }

            Numbers[(keyPath, valueName)] = value;
            Writes.Add((keyPath, valueName, value, null));
        }

        public void WriteString(string keyPath, string valueName, string value)
        {
            if (ThrowOnWrite is { } failure)
            {
                throw failure;
            }

            Strings[(keyPath, valueName)] = value;
            Writes.Add((keyPath, valueName, null, value));
        }

        public void RemoveValue(string keyPath, string valueName)
        {
            Numbers.Remove((keyPath, valueName));
            Strings.Remove((keyPath, valueName));
            Removals.Add(valueName);
        }
    }
}
