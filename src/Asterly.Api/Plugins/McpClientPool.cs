using System.Net.Http;
using System.Text.Json;
using Asterly.Api.Data;
using Asterly.Api.Network;
using Microsoft.Extensions.Configuration;
using ModelContextProtocol.Client;

namespace Asterly.Api.Plugins;

/// <summary>
/// Keeps one connected MCP client (and, for stdio servers, one server process) per plugin so that stateful servers
/// keep their state between tool calls and slow servers are not cold-started on every call. A client is recreated
/// when the plugin's command or config changes or when it was discarded after a failure, and disposed when the
/// plugin is updated or deleted and on shutdown.
/// </summary>
public sealed class McpClientPool(
    Func<PluginRegistryEntry, CancellationToken, Task<McpClient>>? connect = null,
    TimeSpan? connectTimeout = null,
    IConfiguration? configuration = null,
    IServiceScopeFactory? scopeFactory = null) : IAsyncDisposable
{
    private static readonly TimeSpan DefaultConnectTimeout = TimeSpan.FromSeconds(10);

    private sealed class Slot(string fingerprint, Task<McpClient> client)
    {
        public string Fingerprint { get; } = fingerprint;
        public Task<McpClient> Client { get; } = client;
        public Task<IReadOnlyList<McpClientTool>>? Tools { get; set; }
    }

    private readonly Func<PluginRegistryEntry, CancellationToken, Task<McpClient>> _connect =
        connect ?? ((entry, ct) => ConnectAsync(entry, ct, configuration));
    private readonly TimeSpan _connectTimeout = connectTimeout ?? DefaultConnectTimeout;
    private readonly Dictionary<string, Slot> _slots = [];
    private readonly Lock _gate = new();
    private bool _disposed;

    public async Task<McpClient> GetClientAsync(PluginRegistryEntry entry, CancellationToken ct)
    {
        var slot = GetOrCreateSlot(entry);
        return await slot.Client.WaitAsync(ct);
    }

    public Task<McpClient> ConnectUnpooledAsync(PluginRegistryEntry entry, CancellationToken ct) =>
        ConnectGuardedAsync(entry, ct, unpooled: true);

    private async Task<McpClient> ConnectGuardedAsync(PluginRegistryEntry entry, CancellationToken ct, bool unpooled = false)
    {
        if (!McpCommandPolicy.IsAllowed(configuration, entry.EndpointOrCommand))
        {
            // The sentence the decision actually gave: #942 added a second rule that refuses for a different reason,
            // and a connect that quoted the command key for an address refusal would send an operator to edit the
            // wrong setting. Same null-fallback as the save path, so an unlocked install reads exactly as before.
            var refusal = McpCommandPolicy.RefusalReason(configuration, entry.EndpointOrCommand);
            if (scopeFactory is not null)
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
                await McpCommandPolicy.RecordDenialAsync(db, entry.EndpointOrCommand, entry.Name, null, ct, refusal);
            }
            throw new InvalidOperationException(refusal ?? McpCommandPolicy.RefusalMessage);
        }

        return unpooled
            ? await ConnectAsync(entry, ct, configuration)
            : await _connect(entry, ct);
    }

    public async Task<IReadOnlyList<McpClientTool>> GetToolsAsync(PluginRegistryEntry entry, CancellationToken ct)
    {
        var slot = GetOrCreateSlot(entry);
        Task<IReadOnlyList<McpClientTool>> tools;
        lock (_gate)
        {
            tools = slot.Tools is { IsFaulted: false, IsCanceled: false }
                ? slot.Tools
                : slot.Tools = LoadToolsAsync(slot);
        }

        return await tools.WaitAsync(ct);
    }

    /// <summary>The tool list loaded for this plugin, or null when it is not loaded yet.</summary>
    public IReadOnlyList<McpClientTool>? TryGetCachedTools(PluginRegistryEntry entry)
    {
        lock (_gate)
        {
            return _slots.TryGetValue(KeyOf(entry), out var slot) &&
                   slot.Fingerprint == FingerprintOf(entry) &&
                   slot.Tools is { IsCompletedSuccessfully: true } tools
                ? tools.Result
                : null;
        }
    }

    /// <summary>Drops and disposes the pooled client of a plugin (after an update, a delete or a failure).</summary>
    public Task InvalidateAsync(Guid pluginId)
    {
        List<Slot> removed = [];
        lock (_gate)
        {
            foreach (var key in _slots.Keys.Where(k => k.StartsWith(pluginId.ToString("N"), StringComparison.Ordinal)).ToList())
            {
                removed.Add(_slots[key]);
                _slots.Remove(key);
            }
        }

        return DisposeSlotsAsync(removed);
    }

    public Task InvalidateAsync(PluginRegistryEntry entry)
    {
        Slot? removed;
        lock (_gate)
        {
            if (!_slots.Remove(KeyOf(entry), out removed))
            {
                return Task.CompletedTask;
            }
        }

        return DisposeSlotsAsync([removed]);
    }

    public async ValueTask DisposeAsync()
    {
        List<Slot> removed;
        lock (_gate)
        {
            _disposed = true;
            removed = [.. _slots.Values];
            _slots.Clear();
        }

        await DisposeSlotsAsync(removed);
    }

    private Slot GetOrCreateSlot(PluginRegistryEntry entry)
    {
        var key = KeyOf(entry);
        var fingerprint = FingerprintOf(entry);
        Slot? stale = null;
        Slot slot;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_slots.TryGetValue(key, out var existing) &&
                existing.Fingerprint == fingerprint &&
                existing.Client is { IsFaulted: false, IsCanceled: false })
            {
                return existing;
            }

            stale = existing;
            var snapshot = Snapshot(entry);
            var connectCts = new CancellationTokenSource(_connectTimeout);
            var client = Task.Run(async () =>
            {
                try
                {
                    return await ConnectGuardedAsync(snapshot, connectCts.Token);
                }
                finally
                {
                    connectCts.Dispose();
                }
            });
            slot = new Slot(fingerprint, client);
            _slots[key] = slot;
        }

        if (stale is not null)
        {
            _ = DisposeSlotsAsync([stale]);
        }

        return slot;
    }

    private static async Task<IReadOnlyList<McpClientTool>> LoadToolsAsync(Slot slot)
    {
        var client = await slot.Client;
        using var cts = new CancellationTokenSource(DefaultConnectTimeout);
        return [.. await client.ListToolsAsync(cancellationToken: cts.Token)];
    }

    private static async Task DisposeSlotsAsync(IEnumerable<Slot> slots)
    {
        foreach (var slot in slots)
        {
            try
            {
                if (slot.Client.IsCompletedSuccessfully)
                {
                    await slot.Client.Result.DisposeAsync();
                }
            }
            catch
            {
                // Best effort: the server may already be gone.
            }
        }
    }

    // The slot key starts with the plugin id so a plugin can be invalidated without its other fields.
    private static string KeyOf(PluginRegistryEntry entry) => $"{entry.Id:N}|{entry.Name}";

    private static string FingerprintOf(PluginRegistryEntry entry) => $"{entry.EndpointOrCommand}\n{entry.ConfigJson}";

    private static PluginRegistryEntry Snapshot(PluginRegistryEntry entry) => new()
    {
        Id = entry.Id,
        Name = entry.Name,
        Kind = entry.Kind,
        EndpointOrCommand = entry.EndpointOrCommand,
        ConfigJson = entry.ConfigJson
    };

    public static async Task<McpClient> ConnectAsync(
        PluginRegistryEntry entry,
        CancellationToken ct,
        IConfiguration? configuration = null)
    {
        var target = entry.EndpointOrCommand.Trim();
        if (!McpCommandPolicy.IsAllowed(configuration, target))
        {
            // The reason the decision gave, not a guess at which rule fired (#942).
            throw new InvalidOperationException(
                McpCommandPolicy.RefusalReason(configuration, target) ?? McpCommandPolicy.RefusalMessage);
        }
        if (Uri.TryCreate(target, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            var handler = new SocketsHttpHandler();
            NetworkProxyConfiguration.Configure(handler, configuration);
            var httpClient = new HttpClient(handler, disposeHandler: true);
            var transport = new HttpClientTransport(new HttpClientTransportOptions
            {
                Endpoint = uri,
                Name = entry.Name
            }, httpClient, ownsHttpClient: true);
            return await McpClient.CreateAsync(transport, cancellationToken: ct);
        }

        var parts = McpPluginProvider.SplitCommandLine(target);
        if (parts.Count == 0)
        {
            throw new InvalidOperationException("MCP command cannot be empty.");
        }

        var args = parts.Skip(1).ToList();
        var config = PluginConfigHelper.ReadStringMap(entry.ConfigJson);
        if (config.TryGetValue("args", out var extraArgs) && !string.IsNullOrWhiteSpace(extraArgs))
        {
            try
            {
                var parsed = JsonSerializer.Deserialize<string[]>(extraArgs);
                if (parsed is not null) args.AddRange(parsed);
            }
            catch (JsonException)
            {
                args.AddRange(McpPluginProvider.SplitCommandLine(extraArgs));
            }
        }

        var stdio = new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = entry.Name,
            Command = parts[0],
            Arguments = args
        });
        return await McpClient.CreateAsync(stdio, cancellationToken: ct);
    }
}
