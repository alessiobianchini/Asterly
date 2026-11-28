using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Net;
using System.Net.Sockets;
using MAFBot.Api;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Win32;

namespace MAFBot.Desktop;

internal sealed class TrayApplicationContext : ApplicationContext
{
    private const string StartupRunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string StartupAppName = "MAFBot";

    private readonly string _dataDir;
    private readonly string _logFile;
    private string _url = Program.DefaultUrl;
    private readonly NotifyIcon _notifyIcon;
    private readonly Icon _trayIcon;
    private readonly ToolStripMenuItem _openItem;
    private readonly ToolStripMenuItem _statusItem;
    private readonly ToolStripMenuItem _startupItem;
    private readonly CancellationTokenSource _cts = new();

    private WebApplication? _webApp;

    public TrayApplicationContext(string[] args)
    {
        _dataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "MAFBot");
        var logsDir = Path.Combine(_dataDir, "logs");
        Directory.CreateDirectory(_dataDir);
        Directory.CreateDirectory(logsDir);
        _logFile = Path.Combine(logsDir, "desktop.log");

        _trayIcon = CreateBrandIcon();

        _statusItem = new ToolStripMenuItem("Status: Starting...") { Enabled = false };
        _startupItem = new ToolStripMenuItem("Start with Windows")
        {
            Checked = IsAutoStartEnabled(),
            CheckOnClick = true
        };
        _startupItem.Click += (_, _) => ToggleAutoStart(_startupItem.Checked);

        _openItem = new ToolStripMenuItem("Open MAFBot", null, (_, _) => Program.OpenBrowser(_url))
        {
            Enabled = false,
            Font = new Font(SystemFonts.MenuFont ?? Control.DefaultFont, FontStyle.Bold)
        };
        var dataFolderItem = new ToolStripMenuItem("Open Data Folder", null, (_, _) => OpenDataFolder());
        var exitItem = new ToolStripMenuItem("Exit", null, (_, _) => _ = ShutdownAndExitAsync());

        var menu = new ContextMenuStrip();
        menu.Items.Add(_openItem);
        menu.Items.Add(_statusItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(dataFolderItem);
        menu.Items.Add(_startupItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(exitItem);

        _notifyIcon = new NotifyIcon
        {
            Icon = _trayIcon,
            Text = "MAFBot — Multi-Agent Workspace",
            ContextMenuStrip = menu,
            Visible = true
        };
        _notifyIcon.DoubleClick += (_, _) =>
        {
            if (_openItem.Enabled) Program.OpenBrowser(_url);
        };

        _ = StartServerAsync(args);
    }

    private async Task StartServerAsync(string[] args)
    {
        try
        {
            _url = ResolveAvailableUrl(5288);
            var dbPath = Path.Combine(_dataDir, "mafbot.db");
            var webRoot = Path.Combine(AppContext.BaseDirectory, "wwwroot");

            _webApp = await MafBotHost.BuildWebApplicationAsync(
                args,
                builder =>
                {
                    builder.WebHost.UseUrls(_url);
                    if (Directory.Exists(webRoot))
                    {
                        builder.WebHost.UseWebRoot(webRoot);
                    }
                    builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["ConnectionStrings:DefaultConnection"] = $"Data Source={dbPath}",
                        ["Cors:AllowedOrigins:0"] = _url,
                        ["Cors:AllowedOrigins:1"] = "http://localhost:5173"
                    });
                },
                _cts.Token);

            await _webApp.StartAsync(_cts.Token);

            try
            {
                File.WriteAllText(Program.GetActiveUrlFilePath(), _url);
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
            _notifyIcon.ShowBalloonTip(
                2500,
                "MAFBot Ready",
                $"Running at {_url}. Double-click the tray icon to open.",
                ToolTipIcon.Info);
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested)
        {
            // Expected on graceful shutdown.
        }
        catch (Exception ex)
        {
            LogError("Server startup failed", ex);
            UpdateStatus("Status: Error (see desktop.log)");
            _notifyIcon.ShowBalloonTip(
                4000,
                "MAFBot Error",
                $"Failed to start local server: {ex.Message}",
                ToolTipIcon.Error);
        }
    }

    private async Task ShutdownAndExitAsync()
    {
        UpdateStatus("Status: Stopping...");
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

            _notifyIcon.Visible = false;
            _notifyIcon.Dispose();
            _trayIcon.Dispose();
            _cts.Dispose();
            ExitThread();
        }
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

    private static bool IsAutoStartEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(StartupRunKeyPath, writable: false);
        return key?.GetValue(StartupAppName) is string value && !string.IsNullOrWhiteSpace(value);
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
            }
            else
            {
                key.DeleteValue(StartupAppName, throwOnMissingValue: false);
            }
        }
        catch (Exception ex)
        {
            LogError("Failed to update auto-start registry key", ex);
        }
    }

    private void LogError(string message, Exception ex)
    {
        try
        {
            File.AppendAllText(
                _logFile,
                $"[{DateTimeOffset.UtcNow:O}] {message}: {ex}{Environment.NewLine}");
        }
        catch
        {
            // Ignore logging failures.
        }
    }

    private static Icon CreateBrandIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);

        using var bgBrush = new SolidBrush(Color.FromArgb(79, 70, 229)); // Indigo 600
        using var path = new GraphicsPath();
        const int radius = 7;
        path.AddArc(1, 1, radius * 2, radius * 2, 180, 90);
        path.AddArc(30 - radius * 2, 1, radius * 2, radius * 2, 270, 90);
        path.AddArc(30 - radius * 2, 30 - radius * 2, radius * 2, radius * 2, 0, 90);
        path.AddArc(1, 30 - radius * 2, radius * 2, radius * 2, 90, 90);
        path.CloseFigure();
        g.FillPath(bgBrush, path);

        using var font = new Font("Segoe UI", 16, FontStyle.Bold, GraphicsUnit.Pixel);
        using var textBrush = new SolidBrush(Color.White);
        var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        g.DrawString("M", font, textBrush, new RectangleF(0, 1, 32, 32), sf);

        var handle = bmp.GetHicon();
        return (Icon)Icon.FromHandle(handle).Clone();
    }

    private static string ResolveAvailableUrl(int preferredPort)
    {
        try
        {
            using var probe = new TcpListener(IPAddress.Loopback, preferredPort);
            probe.Start();
            probe.Stop();
            return $"http://127.0.0.1:{preferredPort}";
        }
        catch (SocketException)
        {
            using var dynamicListener = new TcpListener(IPAddress.Loopback, 0);
            dynamicListener.Start();
            var port = ((IPEndPoint)dynamicListener.LocalEndpoint).Port;
            dynamicListener.Stop();
            return $"http://127.0.0.1:{port}";
        }
    }
}
