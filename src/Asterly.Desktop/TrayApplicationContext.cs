using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Asterly.Api;
using Asterly.Api.Endpoints;
using Asterly.Api.Data;
using Asterly.Api.Orchestration;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;

namespace Asterly.Desktop;

internal sealed class TrayApplicationContext : ApplicationContext
{
    private const string StartupRunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string StartupAppName = "Asterly";
    private const string LegacyStartupAppName = "MAFBot";
    private const string SettingsKeyPath = @"Software\Asterly";
    private const string LegacySettingsKeyPath = @"Software\MAFBot";
    private const string NotificationsValueName = "DesktopNotifications";

    private readonly string _dataDir;
    private readonly string _logFile;
    private readonly SessionJournal _session;
    private readonly DateTimeOffset? _restartedAutomaticallyAt;
    private string _url = Program.DefaultUrl;
    // #963: how the URL above was chosen decides whether the ready balloon has to warn that browser-stored settings
    // look reset. Defaults to Preferred so a launch that never resolved the port stays silent.
    private WebOriginResolver.PortChoice _portChoice = WebOriginResolver.PortChoice.Preferred;
    private readonly NotifyIcon _notifyIcon;
    private readonly Icon _trayIcon;
    private readonly ToolStripMenuItem _openItem;
    private readonly ToolStripMenuItem _statusItem;
    private readonly ToolStripMenuItem _updateItem;
    private readonly ToolStripMenuItem _startupItem;
    private readonly ToolStripMenuItem _notificationsItem;
    private readonly SynchronizationContext _ui;
    private HttpClient? _updateHttpClient;
    private readonly CancellationTokenSource _cts = new();

    private WebApplication? _webApp;
    private UpdateCheckResult? _availableUpdate;
    private bool _isUpdatingOrChecking;
    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint esFlags);
    private const uint EsContinuous = 0x80000000, EsSystemRequired = 0x1, EsDisplayRequired = 0x2;
    private RunNotificationFeed? _runNotifications;
    private Guid? _balloonRoomId;

    public TrayApplicationContext(string[] args)
    {
        _dataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "MAFBot");
        var logsDir = Path.Combine(_dataDir, "logs");
        Directory.CreateDirectory(_dataDir);
        Directory.CreateDirectory(logsDir);
        _logFile = Path.Combine(logsDir, "desktop.log");
        _session = new SessionJournal(_dataDir, Program.AppendLog);
        // Issue #209: a run that died silently is only trustworthy if the next one says it was started by the supervisor.
        // The notice is consumed - and logged - here rather than at the "Running" balloon, so a start that later fails
        // cannot swallow the only evidence that the supervisor restarted this app.
        _restartedAutomaticallyAt = _session.TakeRestartNotice();
        if (_restartedAutomaticallyAt is { } noticeAt)
        {
            Program.AppendLog($"Started by the auto-restart supervisor at {noticeAt:O}.");
        }
        try
        {
            _session.MarkRunning();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Program.AppendLog($"Could not record the start of this session: {ex.GetType().Name}");
        }

        // Issue 298: Windows ends the session without running ShutdownAndExitAsync; record a clean exit first.
        var sessionEnd = new SessionEndRecorder(_session.MarkCleanExit, Program.AppendLog);
        Microsoft.Win32.SystemEvents.SessionEnding += (_, _) => sessionEnd.OnSessionEnding();

        _trayIcon = LoadBrandIcon();

        _statusItem = new ToolStripMenuItem("Status: Starting...") { Enabled = false };
        _startupItem = new ToolStripMenuItem("Start with Windows")
        {
            Checked = IsAutoStartEnabled(),
            CheckOnClick = true
        };
        _startupItem.Click += (_, _) => ToggleAutoStart(_startupItem.Checked);
        _notificationsItem = new ToolStripMenuItem("Notify on Approvals and Finished Runs")
        {
            Checked = AreNotificationsEnabled(),
            CheckOnClick = true
        };
        _notificationsItem.Click += (_, _) => SetNotificationsEnabled(_notificationsItem.Checked);

        _openItem = new ToolStripMenuItem("Open Asterly", null, (_, _) => Program.OpenBrowser(BuildSignInUrl()))
        {
            Enabled = false,
            Font = new Font(SystemFonts.MenuFont ?? Control.DefaultFont, FontStyle.Bold)
        };
        var openAsAppItem = new ToolStripMenuItem("Open as App", null, (_, _) => Program.OpenAsApp(BuildSignInUrl())) { Enabled = false };
        _openItem.EnabledChanged += (_, _) => openAsAppItem.Enabled = _openItem.Enabled;
        var dataFolderItem = new ToolStripMenuItem("Open Data Folder", null, (_, _) => OpenDataFolder());
        _updateItem = new ToolStripMenuItem("Check for Updates...", null, (_, _) => _ = HandleUpdateMenuClickAsync())
        {
            Enabled = false
        };
        var exitItem = new ToolStripMenuItem("Exit", null, (_, _) =>
        {
            if (ConfirmCancelActiveRuns("Exit"))
            {
                _ = ShutdownAndExitAsync(LastExitKind.Deliberate);
            }
        });

        var menu = new ContextMenuStrip();
        // Creating the first control installed the WinForms context: run notifications are posted back to it.
        _ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
        menu.Items.Add(_openItem);
        menu.Items.Add(openAsAppItem);
        menu.Items.Add(_statusItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(dataFolderItem);
        menu.Items.Add(_updateItem);
        menu.Items.Add(_startupItem);
        menu.Items.Add(_notificationsItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(exitItem);

        _notifyIcon = new NotifyIcon
        {
            Icon = _trayIcon,
            Text = "Asterly — Multi-Agent Workspace",
            ContextMenuStrip = menu,
            Visible = true
        };
        _notifyIcon.BalloonTipClicked += (_, _) =>
        {
            if (_balloonRoomId is { } roomId)
            {
                Program.OpenBrowser(BuildSignInUrl($"/?room={roomId}"));
            }
            else if (_availableUpdate is not null)
            {
                _ = PromptAndInstallUpdateAsync(_availableUpdate);
            }
        };
        _notifyIcon.DoubleClick += (_, _) =>
        {
            if (_openItem.Enabled) Program.OpenBrowser(BuildSignInUrl());
        };

        _ = StartServerAsync(args);
    }

    private async Task StartServerAsync(string[] args)
    {
        try
        {
            (_url, _portChoice) = ResolveAvailableUrl(WebOriginResolver.PreferredPort);
            var dbPath = Path.Combine(_dataDir, "mafbot.db");
            var webRoot = Path.Combine(AppContext.BaseDirectory, "wwwroot");

            // The web root must be supplied before the builder is created: calling UseWebRoot afterwards
            // throws NotSupportedException on recent .NET 11 runtimes and the server never starts.
            var hostArgs = Directory.Exists(webRoot)
                ? args.Append($"--webroot={webRoot}").ToArray()
                : args;

            _webApp = await AsterlyHost.BuildWebApplicationAsync(
                hostArgs,
                builder =>
                {
                    builder.Logging.AddProvider(new RollingFileLoggerProvider(
                        Path.Combine(_dataDir, "logs", "api.log"),
                        Microsoft.Extensions.Logging.LogLevel.Warning));
                    builder.WebHost.UseUrls(_url);
                    var configuredWikiRoot = builder.Configuration["Wiki:RootPath"];
                    builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["ConnectionStrings:DefaultConnection"] = $"Data Source={dbPath}",
                        ["Cors:AllowedOrigins:0"] = _url,
                        ["Cors:AllowedOrigins:1"] = "http://localhost:5173",
                        ["Wiki:RootPath"] = string.IsNullOrWhiteSpace(configuredWikiRoot)
                            ? Path.Combine(_dataDir, "wiki")
                            : configuredWikiRoot
                    });
                },
                _cts.Token);

            _updateHttpClient = GitHubUpdateService.CreateUpdateClient(_webApp.Configuration);
            await _webApp.StartAsync(_cts.Token);
            StartUpdateChecks();
            _runNotifications = _webApp.Services.GetService<RunNotificationFeed>();
            if (_runNotifications is not null)
            {
                _runNotifications.Published += OnRunNotification;
            }

            try
            {
                File.WriteAllText(Program.GetActiveUrlFilePath(), _url);
                // Recorded here rather than before the host was built (#960 review): a launch that never served kept
                // no browser storage at its origin, so remembering its port would only have moved the next launch to
                // an origin the user never used, and remembered-port.txt would disagree with active-url.txt - one
                // describing a failed launch, the other the last healthy one. Both files now describe a launch that
                // actually served, which is the only case where the origin is worth preserving.
                WebOriginResolver.WriteRememberedPort(
                    Program.GetRememberedPortFilePath(),
                    new Uri(_url).Port);
            }
            catch
            {
                // Non-fatal if active-url.txt cannot be written.
            }

            if (_notifyIcon.ContextMenuStrip?.InvokeRequired == true)
            {
                _notifyIcon.ContextMenuStrip.BeginInvoke(() => _openItem.Enabled = true);
            }
            else
            {
                _openItem.Enabled = true;
            }

            UpdateStatus($"Status: Running ({_url})");
            // Computed once: it decides both the icon and how long the balloon stays up, and reading it twice would
            // let the two halves of one message disagree if a fourth PortChoice is ever added.
            var originMoved = WebOriginResolver.WarnsThatOriginMoved(_portChoice);
            if (_restartedAutomaticallyAt is { } restartedAt)
            {
                // Issue #209: the evidence is already in desktop.log (written at construction); the balloon tells it once more, visibly.
                // #963: the restart sentence is passed in as the body's preamble rather than shown on its own, because two
                // messages cannot share one balloon and an origin that moved during a restart still has to say so - port
                // contention concentrates on exactly this path (the instance that crashed may still hold the port).
                _notifyIcon.ShowBalloonTip(
                    6000,
                    "Asterly Restarted Automatically",
                    WebOriginResolver.BalloonBody(
                        _url,
                        _portChoice,
                        $"Asterly stopped unexpectedly and was restarted at " +
                        $"{restartedAt.ToLocalTime():HH:mm}. See desktop.log for the reason."),
                    originMoved ? ToolTipIcon.Warning : ToolTipIcon.Info);
            }
            else
            {
                // Issue #963: an ephemeral launch moved the origin, which resets every origin-partitioned localStorage
                // entry (theme, drafts, the #954/#955 verdicts). Until now that was only in desktop.log, so the user
                // saw settings quietly reset with no explanation. Title, body and icon all come from the resolver, so
                // the balloon can never contradict the line the same choice logs (#947/#949 drift precedent).
                _notifyIcon.ShowBalloonTip(
                    originMoved ? 6000 : 2500,
                    WebOriginResolver.BalloonTitle(_portChoice),
                    WebOriginResolver.BalloonBody(_url, _portChoice),
                    originMoved ? ToolTipIcon.Warning : ToolTipIcon.Info);
            }

            // Issue #209: a repair install, a moved install folder or a build that predates the task leaves a machine
            // that asked to start at sign-in with no watcher, so nothing restarts it. Repaired off the UI thread
            // (schtasks /query is allowed 10 s) and only behind that same explicit opt-in: never new persistence.
            // #234: the same pass has to notice when the settings switched the feature off. Registering here on the
            // strength of the Run key alone re-created the task every launch for a user who had opted out of restarts,
            // which is persistence implementing a behaviour that no longer exists.
            _ = Task.Run(() =>
            {
                try
                {
                    MigrateLegacyAutoStart();
                    if (IsAutoStartEnabled())
                    {
                        WatchdogTask.KeepRegistered(
                            Environment.ProcessPath,
                            autoRestartEnabled: AutoRestartsEnabled(),
                            log: Program.AppendLog);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    LogError("Failed to verify the auto-restart watchdog task", ex);
                }
            });

            try
            {
                _webApp.Services.GetRequiredService<AppSettingsNotifier>().Changed += s => ApplyKeepAwake(s.KeepAwakeEnabled);
                ApplyKeepAwake((await AppSettingsApi.ReadAsync(_webApp.Services, _cts.Token)).KeepAwakeEnabled);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogError("Failed to apply keep-awake setting", ex);
            }
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested)
        {
            // Expected on graceful shutdown.
        }
        catch (Exception ex)
        {
            LogError("Server startup failed", ex);
            // A build that cannot start must still be able to find the release that fixes it, so the updater does
            // not depend on the host (or on a proxy setting that may be the very thing that failed).
            StartUpdateChecks();
            UpdateStatus("Status: Error (see desktop.log)");
            _notifyIcon.ShowBalloonTip(
                4000,
                "Asterly Error",
                $"Failed to start local server: {ex.Message}",
                ToolTipIcon.Error);
        }
    }

    private async Task ShutdownAndExitAsync(LastExitKind reason = LastExitKind.Clean)
    {
        // Issue #209: the supervisor uses this marker to tell "the user chose Exit" from "the process vanished".
        UpdateStatus("Status: Stopping...");
        Program.AppendLog($"Shutdown requested ({reason}).");
        try
        {
            if (reason == LastExitKind.Deliberate)
            {
                _session.MarkDeliberateExit();
            }
            else
            {
                _session.MarkCleanExit();
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogError("Failed to record the shutdown reason", ex);
        }
        if (_runNotifications is not null)
        {
            _runNotifications.Published -= OnRunNotification;
        }

        try
        {
            await _cts.CancelAsync();
            if (_webApp is not null)
            {
                using var stopCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await _webApp.StopAsync(stopCts.Token);
                await _webApp.DisposeAsync();
            }
        }
        catch (Exception ex)
        {
            LogError("Error during shutdown", ex);
        }
        finally
        {
            try
            {
                var urlFile = Program.GetActiveUrlFilePath();
                if (File.Exists(urlFile)) File.Delete(urlFile);
            }
            catch
            {
                // Ignore cleanup failure.
            }

            SetThreadExecutionState(EsContinuous); // release keep-awake; runs on the UI thread
            _notifyIcon.Visible = false;
            _notifyIcon.Dispose();
            _trayIcon.Dispose();
            _updateHttpClient?.Dispose();
            _cts.Dispose();
            ExitThread();
        }
    }

    /// <summary>Execution state is per thread, so it is always set on the long-lived UI thread.</summary>
    private void ApplyKeepAwake(bool enabled)
    {
        var flags = enabled ? EsContinuous | EsSystemRequired | EsDisplayRequired : EsContinuous;
        _ui.Post(_ => SetThreadExecutionState(flags), null);
    }

    private void UpdateStatus(string text)
    {
        if (_notifyIcon.ContextMenuStrip?.InvokeRequired == true)
        {
            _notifyIcon.ContextMenuStrip.BeginInvoke(() => _statusItem.Text = text);
            return;
        }
        _statusItem.Text = text;
    }

    private async Task RunPeriodicUpdateCheckAsync()
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(10), _cts.Token);
            while (!_cts.IsCancellationRequested)
            {
                await CheckForUpdatesSilentlyAsync();
                await Task.Delay(TimeSpan.FromHours(6), _cts.Token);
            }
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested)
        {
            // Expected on shutdown.
        }
    }

    private async Task CheckForUpdatesSilentlyAsync()
    {
        try
        {
            if (IsMachineWideInstall())
            {
                SetUpdateMenuItemText("Updates managed by IT");
                return;
            }

            var current = GitHubUpdateService.GetCurrentVersion();
            var result = await GitHubUpdateService.CheckForUpdateAsync(GetUpdateHttpClient(), current, _cts.Token);
            if (result is { UpdateAvailable: true })
            {
                _availableUpdate = result;
                SetUpdateMenuItemText($"Update Available ({result.LatestTag})...");
                _balloonRoomId = null;
                _notifyIcon.ShowBalloonTip(
                    5000,
                    $"Asterly {result.LatestTag} Available",
                    "Click here or open the tray menu to update Asterly.",
                    ToolTipIcon.Info);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogError("Background update check failed", ex);
        }
    }

    private async Task HandleUpdateMenuClickAsync()
    {
        if (_isUpdatingOrChecking)
        {
            return;
        }

        if (IsMachineWideInstall())
        {
            SetUpdateMenuItemText("Updates managed by IT");
            MessageBox.Show(
                "Updates for this installation are managed by your IT administrator. Contact them to install updates.",
                "Asterly Updates",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
            return;
        }

        if (_availableUpdate is { UpdateAvailable: true } pending)
        {
            await PromptAndInstallUpdateAsync(pending);
            return;
        }

        _isUpdatingOrChecking = true;
        SetUpdateMenuItemText("Checking for Updates...");
        try
        {
            var current = GitHubUpdateService.GetCurrentVersion();
            var result = await GitHubUpdateService.CheckForUpdateAsync(GetUpdateHttpClient(), current, _cts.Token);
            if (result is { UpdateAvailable: true })
            {
                _availableUpdate = result;
                SetUpdateMenuItemText($"Update Available ({result.LatestTag})...");
                _isUpdatingOrChecking = false;
                await PromptAndInstallUpdateAsync(result);
            }
            else
            {
                SetUpdateMenuItemText("Check for Updates...");
                MessageBox.Show(
                    $"Asterly v{current.ToString(3)} is up to date.",
                    "Asterly Updates",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            SetUpdateMenuItemText("Check for Updates...");
            LogError("Manual update check failed", ex);
            MessageBox.Show(
                $"Could not check for updates: {ex.Message}",
                "Asterly Updates",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
        }
        finally
        {
            _isUpdatingOrChecking = false;
        }
    }

    // Machine-wide installs and machines whose Updates:Enabled policy is 0 both leave updates to the administrator.
    private static bool IsMachineWideInstall() => GitHubUpdateService.IsManagedByAdministrator(
        () => Environment.ProcessPath,
        () => Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        Asterly.Api.Orchestration.UpdatePolicy.IsDisabledByMachinePolicy);

    private async Task PromptAndInstallUpdateAsync(UpdateCheckResult update)
    {
        if (_isUpdatingOrChecking)
        {
            return;
        }

        _isUpdatingOrChecking = true;
        try
        {
            var current = GitHubUpdateService.GetCurrentVersion();
            var answer = MessageBox.Show(
                $"Asterly {update.LatestTag} is available (current: v{current.ToString(3)}).\n\nDownload and install the update now?",
                "Asterly Update Available",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Information);

            if (answer != DialogResult.Yes)
            {
                return;
            }

            if (!string.IsNullOrWhiteSpace(update.SetupDownloadUrl) && !ConfirmCancelActiveRuns("Install the update"))
            {
                return;
            }

            if (string.IsNullOrWhiteSpace(update.SetupDownloadUrl))
            {
                Program.OpenBrowser(update.ReleaseUrl);
                return;
            }

            SetUpdateMenuItemText($"Downloading {update.LatestTag}...");
            var setupPath = await GitHubUpdateService.DownloadSetupAsync(
                GetUpdateHttpClient(),
                update.SetupDownloadUrl,
                update.ChecksumsDownloadUrl,
                update.LatestTag,
                Program.AppendLog,
                _cts.Token);
            // #224: RelaunchViaInstaller writes the clean-exit marker *before* starting the setup, so a Restart Manager
            // kill during the silent install cannot be misread as a crash and restarted from the old files. When the
            // marker cannot be written it starts nothing and we stay up: an unverifiable handover would let the
            // watchdog resuscitate the previous version over the installer's files.
            if (!GitHubUpdateService.RelaunchViaInstaller(_session, setupPath, update.LatestTag, Program.AppendLog))
            {
                SetUpdateMenuItemText("Check for Updates...");
                MessageBox.Show(
                    $"The update could not be started (see desktop.log for the reason). Asterly is still running; install v{update.LatestTag.TrimStart('v')} manually from {update.ReleaseUrl}.",
                    "Asterly Update Error",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
                return;
            }

            await ShutdownAndExitAsync();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            SetUpdateMenuItemText($"Update Available ({update.LatestTag})...");
            LogError("Update download failed", ex);
            MessageBox.Show(
                $"The update was not installed: {ex.Message}\n\nYou can download it manually from {update.ReleaseUrl}",
                "Asterly Update Error",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
        }
        finally
        {
            _isUpdatingOrChecking = false;
        }
    }

    private bool _updateChecksStarted;

    /// <summary>Creates the updater client (with the host's proxy settings when it has them) and starts the checks once.</summary>
    private void StartUpdateChecks()
    {
        if (_updateChecksStarted)
        {
            return;
        }

        _updateChecksStarted = true;
        try
        {
            _updateHttpClient ??= GitHubUpdateService.CreateUpdateClient();
            if (_notifyIcon.ContextMenuStrip?.InvokeRequired == true)
            {
                _notifyIcon.ContextMenuStrip.BeginInvoke(() => _updateItem.Enabled = true);
            }
            else
            {
                _updateItem.Enabled = true;
            }

            _ = RunPeriodicUpdateCheckAsync();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogError("Failed to start the update checks", ex);
        }
    }

    private HttpClient GetUpdateHttpClient() =>
        _updateHttpClient ?? throw new InvalidOperationException("The updater is not ready until the API host starts.");

    private void SetUpdateMenuItemText(string text)
    {
        if (_notifyIcon.ContextMenuStrip?.InvokeRequired == true)
        {
            _notifyIcon.ContextMenuStrip.BeginInvoke(() => _updateItem.Text = text);
            return;
        }
        _updateItem.Text = text;
    }

    private void OpenDataFolder()
    {
        try
        {
            Process.Start(new ProcessStartInfo(_dataDir) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            LogError("Failed to open data folder", ex);
        }
    }

    /// <summary>Raised on the orchestrator's thread: look the room up there, show the balloon on the UI thread.</summary>
    private void OnRunNotification(OrchestratorEvent item)
    {
        if (!_notificationsItem.Checked || item is RunFinishedEvent { Reason: "Cancelled" })
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                var roomName = await GetRoomNameAsync(item.RoomId) ?? "Asterly";
                var (title, text) = item switch
                {
                    ApprovalRequiredEvent approval => ($"Approval needed: {roomName}", $"{approval.BotName}: {approval.Title}"),
                    RunFinishedEvent finished => ($"Run finished: {roomName}", finished.Reason),
                    _ => (string.Empty, string.Empty)
                };
                if (title.Length == 0)
                {
                    return;
                }

                _ui.Post(_ =>
                {
                    _balloonRoomId = item.RoomId;
                    _notifyIcon.ShowBalloonTip(
                        5000,
                        Clip(title, 63),
                        Clip(string.IsNullOrWhiteSpace(text) ? "Click to open the room." : text, 255),
                        item is ApprovalRequiredEvent ? ToolTipIcon.Warning : ToolTipIcon.Info);
                }, null);
            }
            catch (Exception ex)
            {
                LogError("Run notification failed", ex);
            }
        });
    }

    private async Task<string?> GetRoomNameAsync(Guid roomId)
    {
        if (_webApp is null)
        {
            return null;
        }

        await using var scope = _webApp.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
        return await db.ChatRooms.Where(r => r.Id == roomId).Select(r => r.Name).FirstOrDefaultAsync(_cts.Token);
    }

    // Windows truncates balloon titles at 63 and text at 255 characters; clip with an ellipsis instead.
    private static string Clip(string value, int max) => value.Length <= max ? value : value[..(max - 1)] + "…";

    private static bool AreNotificationsEnabled()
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

    private void SetNotificationsEnabled(bool enable)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(SettingsKeyPath);
            key.SetValue(NotificationsValueName, enable ? 1 : 0, RegistryValueKind.DWord);
        }
        catch (Exception ex)
        {
            LogError("Failed to save the notification setting", ex);
        }
    }

    private static bool IsAutoStartEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(StartupRunKeyPath, writable: false);
        return HasValue(key, StartupAppName) || HasValue(key, LegacyStartupAppName);
    }

    private static bool HasValue(Microsoft.Win32.RegistryKey? key, string name) =>
        key?.GetValue(name) is string value && !string.IsNullOrWhiteSpace(value);

    /// <summary>
    /// Issue 433: a build from before the rename registered sign-in start as "MAFBot" and pointed it at MAFBot.exe,
    /// which the installer removes. Re-point the entry at this executable under the new name and drop the old one, so
    /// the user's choice survives the upgrade. A machine that never opted in has no old value and gets nothing.
    /// </summary>
    private static void MigrateLegacyAutoStart()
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
            Program.AppendLog("Moved the sign-in start entry from the name MAFBot to Asterly.");
        }
    }

    private void ToggleAutoStart(bool enable)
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
                WatchdogTask.KeepRegistered(exePath, AutoRestartsEnabled(), Program.AppendLog);
            }
            else
            {
                key.DeleteValue(StartupAppName, throwOnMissingValue: false);
                key.DeleteValue(LegacyStartupAppName, throwOnMissingValue: false);
                WatchdogTask.Unregister(Program.AppendLog);
            }
        }
        catch (Exception ex)
        {
            LogError("Failed to update auto-start registry key", ex);
        }
    }

    /// <summary>
    /// What <c>Resilience:AutoRestart</c> says about this install, read from the same file the watcher reads so the two
    /// halves of the feature cannot disagree (#234). Unreadable settings answer "restarts are on", matching
    /// <see cref="RestartSupervisor.ReadOptions"/>: a file this app cannot parse must not silently delete the
    /// persistence that keeps it alive.
    /// </summary>
    private static bool AutoRestartsEnabled() =>
        RestartSupervisor.WillRestartAnything(RestartSupervisor.ReadOptions(Program.DataDir, Program.AppendLog));

    /// <summary>
    /// Issue 303: asks before an exit or an update cancels bot runs. No active runs means no prompt. The default button
    /// is No, the non-destructive answer.
    /// </summary>
    private bool ConfirmCancelActiveRuns(string action)
    {
        var runs = _webApp?.Services.GetService<Asterly.Api.Orchestration.InMemoryRunRegistry>()?.ActiveRunCount ?? 0;
        var message = ActiveRunsGuard.ConfirmationMessage(runs, action);
        return message is null
            || MessageBox.Show(message, "Asterly", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes;
    }

    // Through the capped writer (issue 301): the 1 MiB cap and the single archive apply to errors too.
    private void LogError(string message, Exception ex) => Program.AppendError(_logFile, message, ex);

    private static Icon LoadBrandIcon()
    {
        const string resourceName = "Asterly.Desktop.Assets.asterly.ico";
        using var stream = typeof(TrayApplicationContext).Assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Embedded brand icon '{resourceName}' was not found.");
        using var icon = new Icon(stream);
        return (Icon)icon.Clone();
    }

    /// <summary>
    /// Opens the UI through a single-use login code, so the browser gets the access cookie
    /// without the access token ever appearing in the URL or browser history.
    /// </summary>
    private string BuildSignInUrl(string returnUrl = "/")
    {
        var gate = _webApp?.Services.GetService<Asterly.Api.Security.AccessGate>();
        return gate is null
            ? _url + returnUrl
            : $"{_url}/auth/login?code={Uri.EscapeDataString(gate.IssueLoginCode())}&returnUrl={Uri.EscapeDataString(returnUrl)}";
    }

    private static (string Url, WebOriginResolver.PortChoice Choice) ResolveAvailableUrl(int preferredPort)
    {
        var (port, choice) = WebOriginResolver.Resolve(
            WebOriginResolver.ReadRememberedPort(Program.GetRememberedPortFilePath()),
            preferredPort,
            IsPortAvailable,
            PickEphemeralPort);

        if (WebOriginResolver.DescribeChoice(port, choice) is { } notice)
        {
            Program.AppendLog(notice);
        }

        // The choice travels with the URL (#963): the balloon below has to know whether this launch moved the origin,
        // and deriving it here means the tray never keeps a copy of wording owned by the resolver.
        return (WebOriginResolver.UrlFor(port), choice);
    }

    private static bool IsPortAvailable(int port)
    {
        try
        {
            using var probe = new TcpListener(IPAddress.Loopback, port);
            probe.Start();
            probe.Stop();
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    private static int PickEphemeralPort()
    {
        using var dynamicListener = new TcpListener(IPAddress.Loopback, 0);
        dynamicListener.Start();
        var port = ((IPEndPoint)dynamicListener.LocalEndpoint).Port;
        dynamicListener.Stop();
        return port;
    }
}
