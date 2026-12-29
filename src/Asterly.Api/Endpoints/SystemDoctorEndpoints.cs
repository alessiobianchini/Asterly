using Asterly.Api.Agents;
using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using Asterly.Api.Data;
using Asterly.Api.Orchestration;
using Asterly.Api.Plugins;
using Microsoft.EntityFrameworkCore;

namespace Asterly.Api.Endpoints;

/// <summary>One doctor finding. <see cref="Status"/> is "ok", "warn" or "error". Names and messages embed
/// user-entered text (endpoint, plugin and room names), so anything leaving the machine must go through
/// <see cref="SecretRedactor.RedactJson{TValue}"/> rather than rely on this record being secret-free.</summary>
public sealed record DoctorCheck(string Id, string Category, string Name, string Status, string Message);

public sealed record DoctorReport(string Status, DateTimeOffset CheckedAt, IReadOnlyList<DoctorCheck> Checks);

/// <summary>
/// GET /api/system/doctor: database, disk space, keyring, LLM endpoints, enabled plugins and room workspace git state,
/// so configuration problems surface before a run fails mid-way.
/// </summary>
public static class SystemDoctor
{
    public const long DefaultLowDiskSpaceThresholdBytes = 1_073_741_824;
    public const string LowDiskSpaceThresholdKey = "SystemDoctor:LowDiskSpaceThresholdBytes";
    private const string Ok = "ok";
    private const string Warn = "warn";
    private const string Error = "error";
    private const int MaxWorkspaceFolders = 25;
    private static readonly TimeSpan PluginTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan GitTimeout = TimeSpan.FromSeconds(10);
    private static readonly HashSet<string> ConflictCodes = ["DD", "AU", "UD", "UA", "DU", "AA", "UU"];

    public static void MapSystemDoctorEndpoints(this WebApplication app) =>
        app.MapGet("/api/system/doctor", async (
            AsterlyDbContext db,
            SecretProtector protector,
            IHttpClientFactory httpClientFactory,
            IEnumerable<IBotPluginProvider> providers,
            IConfiguration configuration,
            IDiskSpaceInfoProvider diskSpaceInfoProvider,
            CancellationToken ct) => Results.Ok(await RunAsync(
                db, protector, httpClientFactory, providers, configuration, ct, diskSpaceInfoProvider)));

    internal static async Task<DoctorReport> RunAsync(
        AsterlyDbContext db,
        SecretProtector protector,
        IHttpClientFactory httpClientFactory,
        IEnumerable<IBotPluginProvider> providers,
        IConfiguration? configuration = null,
        CancellationToken ct = default,
        IDiskSpaceInfoProvider? diskSpaceInfoProvider = null)
    {
        var checks = new List<DoctorCheck>();
        var databaseOk = await db.Database.CanConnectAsync(ct);
        checks.Add(new DoctorCheck("database", "database", "Database", databaseOk ? Ok : Error,
            databaseOk ? "SQLite database is reachable." : "Cannot open the SQLite database. Check the connection string and file permissions."));

        var scheduled = ScheduledBackup.CheckStatus(
            ScheduledBackupOptions.Read(configuration),
            (db.Database.GetDbConnection() as Microsoft.Data.Sqlite.SqliteConnection)?.DataSource,
            DateTimeOffset.UtcNow);
        checks.Add(new DoctorCheck("backup:scheduled", "backup", "Scheduled backups", scheduled.Status, scheduled.Message));

        var dataSource = (db.Database.GetDbConnection() as Microsoft.Data.Sqlite.SqliteConnection)?.DataSource;
        var threshold = configuration?.GetValue<long>(LowDiskSpaceThresholdKey, DefaultLowDiskSpaceThresholdBytes)
            ?? DefaultLowDiskSpaceThresholdBytes;
        if (threshold > 0 && !string.IsNullOrWhiteSpace(dataSource) &&
            !dataSource.Contains(":memory:", StringComparison.OrdinalIgnoreCase))
        {
            var availableBytes = (diskSpaceInfoProvider ?? new DriveInfoDiskSpaceProvider())
                .GetAvailableFreeSpace(Path.GetFullPath(dataSource));
            var status = availableBytes is null ? Warn : availableBytes < threshold ? Warn : Ok;
            var message = availableBytes is null
                ? "Could not determine free space at the database location."
                : availableBytes < threshold
                    ? $"Only {availableBytes.Value:N0} bytes are free; the low-space threshold is {threshold:N0} bytes."
                    : $"{availableBytes.Value:N0} bytes are free; the low-space threshold is {threshold:N0} bytes.";
            checks.Add(new DoctorCheck("storage", "storage", "Database disk space", status, message));
        }

        var keyringOk = Observability.KeyringStatus(protector) == "ok";
        checks.Add(new DoctorCheck("keyring", "security", "Data protection keyring", keyringOk ? Ok : Error,
            keyringOk ? "Secrets can be encrypted and decrypted." : "The data protection keyring is unavailable; stored secrets cannot be read. Check the keys folder."));

        if (!databaseOk)
        {
            return Report(checks);
        }

        var endpoints = await db.LlmEndpoints.AsNoTracking()
            .OrderByDescending(e => e.IsDefault).ThenBy(e => e.Name)
            .ToListAsync(ct);
        var plugins = await db.PluginRegistryEntries.AsNoTracking()
            .Where(p => p.IsEnabled).OrderBy(p => p.Name)
            .ToListAsync(ct);
        var rooms = await db.ChatRooms.AsNoTracking()
            .Where(r => !r.IsArchived).OrderBy(r => r.Name)
            .Select(r => new { r.Id, r.Name, r.AllowedFoldersJson, r.MemoryUpdatedAt, r.CompactedThroughCreatedAt })
            .ToListAsync(ct);

        foreach (var room in rooms.Take(MaxWorkspaceFolders))
        {
            var waiting = await db.ChatMessages.AsNoTracking()
                .CountAsync(m => m.ChatRoomId == room.Id &&
                                 (room.CompactedThroughCreatedAt == null || m.CreatedAt > room.CompactedThroughCreatedAt), ct);
            if (IsMemoryStale(room.MemoryUpdatedAt, waiting, DateTimeOffset.UtcNow))
            {
                var since = room.MemoryUpdatedAt is { } at ? at.ToLocalTime().ToString("yyyy-MM-dd HH:mm") : "ever";
                checks.Add(new DoctorCheck($"memory:{room.Id}", "memory", $"Memory: {room.Name}", Warn,
                    $"Room '{room.Name}' memory has not been refreshed since {since} and {waiting} messages are waiting. " +
                    "Compaction is failing or too slow: check the default LLM endpoint and the Compaction settings."));
            }
        }

        if (endpoints.Count == 0)
        {
            checks.Add(new DoctorCheck("llm", "llm", "LLM endpoints", Warn, "No LLM endpoint is configured. Add one in Settings → LLM endpoints."));
        }

        var providerList = providers.ToList();
        var endpointChecks = endpoints.Select(e => CheckEndpointAsync(e, httpClientFactory, configuration, ct));
        var pluginChecks = plugins.Select(p => CheckPluginAsync(p, providerList, ct));
        var workspaceChecks = rooms
            .SelectMany(r => ParseFolders(r.AllowedFoldersJson).Select(folder => (r.Id, r.Name, folder)))
            .Take(MaxWorkspaceFolders)
            .Select((w, index) => CheckWorkspaceAsync(w.Id, w.Name, w.folder, index, ct));

        foreach (var check in await Task.WhenAll(endpointChecks.Concat(pluginChecks).Concat(workspaceChecks)))
        {
            if (check is not null)
            {
                checks.Add(check);
            }
        }

        return Report(checks);
    }

    private static readonly TimeSpan MemoryStaleAfter = TimeSpan.FromHours(6);

    /// <summary>A room memory is stale when it is old and enough messages are waiting to be folded into it.</summary>
    internal static bool IsMemoryStale(DateTimeOffset? updatedAt, int waitingMessages, DateTimeOffset now) =>
        waitingMessages > Asterly.Api.Orchestration.RoomMemoryCompactor.MaxUncompactedMessages &&
        (updatedAt is null || now - updatedAt.Value >= MemoryStaleAfter);

    /// <summary>Maps <c>git status --porcelain</c> to a status; null when the folder is not a git work tree.</summary>
    internal static (string Status, int Changes, int Conflicts)? ClassifyGitStatus(int exitCode, string output)
    {
        if (exitCode != 0)
        {
            return null;
        }

        var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(l => l.Length >= 2)
            .ToList();
        var conflicts = lines.Count(l => ConflictCodes.Contains(l[..2]));
        var status = conflicts > 0 ? Error : lines.Count > 0 ? Warn : Ok;
        return (status, lines.Count, conflicts);
    }

    private static DoctorReport Report(List<DoctorCheck> checks)
    {
        var overall = checks.Any(c => c.Status == Error) ? Error : checks.Any(c => c.Status == Warn) ? Warn : Ok;
        return new DoctorReport(overall, DateTimeOffset.UtcNow, checks);
    }

    private static async Task<DoctorCheck?> CheckEndpointAsync(LlmEndpoint endpoint, IHttpClientFactory httpClientFactory, IConfiguration? configuration, CancellationToken ct)
    {
        var label = endpoint.IsDefault ? $"'{endpoint.Name}' (default)" : $"'{endpoint.Name}'";
        var probe = await Observability.ProbeLlmEndpointAuthAsync(endpoint.BaseUrl, endpoint.ApiKey, httpClientFactory, ct, configuration);
        var (status, message) = probe switch
        {
            "reachable" => (Ok, $"LLM endpoint {label} is reachable."),
            "credentials_rejected" => (Error, $"LLM endpoint {label} rejected the API key (HTTP 401/403). Check the API key in Settings → LLM endpoints."),
            "not_configured" => (Error, $"LLM endpoint {label} has no valid http(s) base URL."),
            // Never probed, so the key was not sent: the refusal says which setting decided and which hosts are allowed.
            Observability.BlockedByPolicy => (Error, $"LLM endpoint {label} was not contacted. " +
                (LlmEndpointPolicy.Evaluate(configuration, endpoint.BaseUrl).Refusal ?? "Its host is not allowed by the administrator policy.")),
            _ => (endpoint.IsDefault ? Error : Warn, $"LLM endpoint {label} is unreachable. Check that the server is running and the base URL is correct.")
        };
        return new DoctorCheck($"llm:{endpoint.Id}", "llm", $"LLM: {endpoint.Name}", status, message);
    }

    private static async Task<DoctorCheck?> CheckPluginAsync(PluginRegistryEntry plugin, List<IBotPluginProvider> providers, CancellationToken ct)
    {
        var id = $"plugin:{plugin.Id}";
        var name = $"Plugin: {plugin.Name}";
        var provider = providers.FirstOrDefault(p => string.Equals(p.Kind, plugin.Kind, StringComparison.OrdinalIgnoreCase));
        if (provider is null)
        {
            return new DoctorCheck(id, "plugin", name, Warn, $"Plugin '{plugin.Name}' has no connection tester for kind '{plugin.Kind}'.");
        }

        bool passed;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(PluginTimeout);
            passed = (await provider.TestConnectionAsync(plugin, timeout.Token)).Ok;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            passed = false;
        }

        // Provider messages can include hosts, paths or upstream error text: report only a fixed, safe message.
        return passed
            ? new DoctorCheck(id, "plugin", name, Ok, $"Plugin '{plugin.Name}' passed its connection test.")
            : new DoctorCheck(id, "plugin", name, Error, $"Plugin '{plugin.Name}' failed its connection test. Run Test in Settings → Plugins for details.");
    }

    private static async Task<DoctorCheck?> CheckWorkspaceAsync(Guid roomId, string roomName, string folder, int index, CancellationToken ct)
    {
        var leaf = Path.GetFileName(Path.TrimEndingDirectorySeparator(folder));
        var id = $"workspace:{roomId}:{index}";
        var name = $"Workspace: {roomName}";
        var where = $"Room '{roomName}' folder '{leaf}'";
        if (!Directory.Exists(folder))
        {
            return new DoctorCheck(id, "workspace", name, Warn, $"{where} does not exist.");
        }

        var info = new ProcessStartInfo("git")
        {
            WorkingDirectory = folder,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var arg in new[] { "status", "--porcelain=v1" })
        {
            info.ArgumentList.Add(arg);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(GitTimeout);
        Process? process = null;
        try
        {
            process = Process.Start(info);
            if (process is null)
            {
                return new DoctorCheck(id, "workspace", name, Warn, $"{where}: git could not be started.");
            }

            var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
            _ = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            var result = ClassifyGitStatus(process.ExitCode, await stdout);
            return result switch
            {
                null => null,
                { Conflicts: > 0 } r => new DoctorCheck(id, "workspace", name, Error, $"{where} has {r.Conflicts} merge conflict(s). Resolve them before running bots."),
                { Changes: > 0 } r => new DoctorCheck(id, "workspace", name, Warn, $"{where} has {r.Changes} uncommitted change(s)."),
                _ => new DoctorCheck(id, "workspace", name, Ok, $"{where} is a clean git work tree.")
            };
        }
        catch (Win32Exception)
        {
            return new DoctorCheck(id, "workspace", name, Warn, $"{where}: git is not installed or not on PATH.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new DoctorCheck(id, "workspace", name, Warn, $"{where}: git status timed out.");
        }
        finally
        {
            if (process is { HasExited: false })
            {
                process.Kill(entireProcessTree: true);
            }

            process?.Dispose();
        }
    }

    private static List<string> ParseFolders(string json)
    {
        try
        {
            return (JsonSerializer.Deserialize<List<string>>(string.IsNullOrWhiteSpace(json) ? "[]" : json) ?? [])
                .Where(f => !string.IsNullOrWhiteSpace(f))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (JsonException)
        {
            return [];
        }
    }
}
