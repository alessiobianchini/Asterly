using Asterly.Api.Orchestration;
using Asterly.Desktop;

namespace Asterly.Desktop.Tests;

/// <summary>
/// Issue #224: after a silent self-update Asterly stayed stopped until the next sign-in, because the installer script
/// skipped its launch line under <c>/VERYSILENT</c> and the watcher is not allowed to undo a clean exit. Two orders of
/// failure have to stay impossible: the app must be handed back to the installer, and the handover must happen after
/// the exit marker reaches disk. The second one is the race the supervisor flagged - a silent install can end this
/// process through the Restart Manager before any shutdown code runs, and a marker left as "running" reads as a crash,
/// spends a restart attempt and starts the *old* exe while the files are still being written.
/// </summary>
public sealed class UpdateRelaunchTests : IDisposable
{
    private static void NullLog(string _)
    {
    }

    private readonly string _dir = Directory.CreateTempSubdirectory("mafbot-relaunch-tests-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private SessionJournal Journal() => new(_dir, NullLog);

    /// <summary>The installer script, read from the repository the test was built from (same pattern as the MCP plugin test).</summary>
    private static string InstallerScript()
    {
        var path = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "..", "installer", "Asterly.iss"));
        Assert.True(File.Exists(path), $"installer/Asterly.iss was expected at '{path}' (bin layout changed)");
        return path;
    }

    [Fact]
    public void TheExitMarkerIsAlreadyOnDiskWhenTheInstallerTakesOver()
    {
        var journal = Journal();
        journal.MarkRunning();

        GitHubUpdateService.RelaunchViaInstaller(
            journal,
            setupPath: Path.Combine(_dir, "Asterly-Setup.exe"),
            latestTag: "v9.9.9",
            log: NullLog,
            launchInstaller: _ =>
            {
                // The whole point of #224: whatever happens to this process next, the evidence on disk already says
                // "this run chose to stop", so the keeper must not treat the update as a crash.
                Assert.Equal(LastExitKind.Clean, journal.ReadLastExit());
            });

        Assert.Equal(LastExitKind.Clean, journal.ReadLastExit());
    }

    [Fact]
    public void AFailedInstallerLaunchPutsTheRunningMarkerBackAndKeepsTheAppRecoverable()
    {
        // Issue 299: the app keeps running after a launch failure (antivirus, UAC cancelled), so a clean marker would
        // silently disable crash recovery for the rest of the session.
        var journal = Journal();
        journal.MarkRunning();
        var lines = new List<string>();

        var started = GitHubUpdateService.RelaunchViaInstaller(
            journal,
            setupPath: Path.Combine(_dir, "Asterly-Setup.exe"),
            latestTag: "v9.9.9",
            log: lines.Add,
            launchInstaller: _ => throw new InvalidOperationException("blocked by antivirus"));

        Assert.False(started);
        Assert.Equal(LastExitKind.Running, journal.ReadLastExit());
        Assert.Contains(lines, l => l.Contains("could not be started", StringComparison.Ordinal) && l.Contains("blocked by antivirus", StringComparison.Ordinal));
    }

    [Fact]
    public void AnUpdateThatChoseToStopSpendsNoRestartAttempt()
    {
        // The decision side of the same contract, pinned here because the acceptance of #224 asks that only the
        // installer restarts the app, never the watcher: Clean must beat a full window of earlier crashes.
        Assert.Equal(SupervisorDecision.None,
            RestartSupervisor.Decide(
                new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero),
                LastExitKind.Clean,
                processAlive: false,
                [.. Enumerable.Range(1, 3).Select(i => new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero).AddMinutes(-i))],
                new RestartPolicyOptions(true, 3, TimeSpan.FromMinutes(10))));
    }

    [Fact]
    public void TheHandoverIsLoggedSoSupportCanSeeTheUpdate()
    {
        var lines = new List<string>();

        GitHubUpdateService.RelaunchViaInstaller(
            Journal(),
            setupPath: Path.Combine(_dir, "Asterly-Setup.exe"),
            latestTag: "v9.9.9",
            log: lines.Add,
            launchInstaller: _ => { });

        // Acceptance of #224: desktop.log records the update-then-relaunch. The tag and the fact that the installer -
        // not the watcher - owns the relaunch are what a support reading needs.
        var line = Assert.Single(lines);
        Assert.Contains("9.9.9", line, StringComparison.Ordinal);
        Assert.Contains("installer", line, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TheInstallerIsNotLaunchedWhenTheExitMarkerCannotBeWritten()
    {
        // Fail closed, the same way the supervisor does on an unwritable attempt log: launching a setup we cannot
        // prove we chose to stop would let the keeper read the Restart Manager's kill as a crash and start the old
        // exe over the installer's files. The user keeps the running app and the reason in the log.
        var stateFile = Path.Combine(_dir, "session-state.txt");
        File.WriteAllBytes(stateFile, Array.Empty<byte>());
        File.SetAttributes(stateFile, FileAttributes.ReadOnly);
        var lines = new List<string>();
        var launched = 0;

        try
        {
            var launchedSetup = GitHubUpdateService.RelaunchViaInstaller(
                Journal(), Path.Combine(_dir, "Asterly-Setup.exe"), "v9.9.9", lines.Add, _ => launched++);

            Assert.False(launchedSetup);
            Assert.Equal(0, launched);
            Assert.Contains(lines, l => l.Contains("not started", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            File.SetAttributes(stateFile, FileAttributes.Normal);
        }
    }

    [Fact]
    public void TheInstallerKeepsTheVersionTheBuildPassesIn()
    {
        // Issue 1045: an unconditional #define replaced /DMyAppVersion, so Windows listed every install as 1.8.0.
        var lines = File.ReadAllLines(InstallerScript()).Select(l => l.Trim()).ToArray();
        var define = Assert.Single(lines, l => l.StartsWith("#define MyAppVersion", StringComparison.Ordinal));
        var at = Array.IndexOf(lines, define);

        Assert.Equal("#ifndef MyAppVersion", lines[at - 1]);
        Assert.Equal("#endif", lines[at + 1]);
        Assert.Contains("AppVersion={#MyAppVersion}", lines);
    }

    [Fact]
    public void TheSilentInstallerIsToldToLaunchTheApp()
    {
        var launchLine = File.ReadLines(InstallerScript())
            .Where(l => l.TrimStart().StartsWith("Filename:", StringComparison.Ordinal) && l.Contains("{app}\\{#MyAppExeName}", StringComparison.Ordinal))
            .ToArray();

        // One [Run] line for the exe: no skipifsilent (that flag is what left the app stopped after every silent
        // self-update) and nowait postinstall so it neither blocks the install nor needs a click.
        var entry = Assert.Single(launchLine, l => !l.Contains("--unregister-watchdog", StringComparison.Ordinal));
        Assert.DoesNotContain("skipifsilent", entry, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("nowait", entry, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("postinstall", entry, StringComparison.OrdinalIgnoreCase);
        // PrivilegesRequired=lowest plus a possible elevated setup: without this flag the tray can come back with the
        // installer's token instead of the user's session.
        Assert.Contains("runascurrentuser", entry, StringComparison.OrdinalIgnoreCase);
        // Issue 1029: started directly, the app inherits Setup's RedirectionGuard and hands it to every bot terminal, where
        // junctions then fail. Explorer passes the launch to the running shell, which does not carry it.
        Assert.Contains("Filename: \"{win}\\explorer.exe\"; Parameters: \"\"\"{app}\\{#MyAppExeName}\"\"\"", entry, StringComparison.Ordinal);
    }
}
