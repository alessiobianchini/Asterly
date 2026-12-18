using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Asterly.Api.Data;
using Asterly.Api.Plugins;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Asterly.Api.Tests;

/// <summary>
/// Red tests for issue 585 (test-first per room rule 9; @SecurityEngineer owns the fix on this branch).
///
/// An MCP plugin's EndpointOrCommand is started as a process, so anyone holding the access token can register
/// "powershell -enc ..." and have it run the next time a bot loads that plugin's tools. Nothing checks it today:
/// PluginsEndpoints.cs:33-61 / :63-104 validate name, duplicate and endpoint shape only, and
/// McpClientPool.cs:238-243 builds a StdioClientTransport straight from the stored string.
///
/// The policy contract asserted here is the one named in the issue body:
///   AllowedMcpCommands  - list of executables a stdio plugin may run  (e.g. "npx")
///   AllowedPluginKinds  - list of kinds that may exist at all         (e.g. "builtin:web-search,mcp")
/// Absent or empty = no restriction (AC3, same "no policy means no change" promise as TurboModePolicy.cs:22-26).
/// If the implementation namespaces the keys (Plugins:AllowedMcpCommands), change the two constants only.
///
/// Enforcement must sit BEFORE the connect delegate, not inside the static
/// McpClientPool.ConnectAsync(entry, ct, configuration): McpClientPool.cs:17/:30-31 lets a caller (and every test)
/// inject its own transport factory, and ConnectUnpooledAsync (:43-44) skips the injected one entirely. Those two
/// facts are what tests 3 and 4 pin down.
/// </summary>
public class McpAllowlistPolicyTests
{
    private const string AllowedMcpCommandsKey = "AllowedMcpCommands";
    private const string AllowedPluginKindsKey = "AllowedPluginKinds";

    /// <summary>Reaches the process seam but is never a real executable, so a missing check cannot run code in CI.</summary>
    private const string ForbiddenCommand = "asterly-585-not-a-real-executable -enc AAAA";

    private const string AllowedCommand = "npx";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>Thrown only by the fake transport factory, so seeing it means a process was about to start.</summary>
    private sealed class TransportFactoryCalledException : Exception;

    private static WebApplicationFactory<Program> Factory(params (string Key, string? Value)[] settings)
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"asterly-mcp-allowlist-{Guid.NewGuid():N}.db");
        return new WebApplicationFactory<Program>().WithWebHostBuilder(host =>
        {
            host.UseSetting("ConnectionStrings:DefaultConnection", $"Data Source={dbPath}");
            foreach (var (key, value) in settings)
            {
                if (value is not null)
                {
                    host.UseSetting(key, value);
                }
            }
        });
    }

    // ConfigurationManager (not ConfigurationBuilder): it is IDisposable, so the call sites can keep `using var`.
    private static ConfigurationManager Configuration(params (string Key, string? Value)[] settings)
    {
        var configuration = new ConfigurationManager();
        foreach (var (key, value) in settings)
        {
            configuration[key] = value;
        }

        return configuration;
    }

    /// <summary>The whole message chain, so a refusal still names the key when the pool wraps it in another exception.</summary>
    private static string MessagesOf(Exception? error)
    {
        var messages = new List<string>();
        for (var current = error; current is not null; current = current.InnerException)
        {
            messages.Add(current.Message);
        }

        return string.Join(" | ", messages);
    }

    /// <summary>True when the exception chain contains the fake factory's throw, i.e. a process was about to start.</summary>
    private static bool ReachesTransport(Exception? error) =>
        error is TransportFactoryCalledException || (error?.InnerException is not null && ReachesTransport(error.InnerException));

    private static PluginRegistryEntry Entry(string command, string kind = "MCP") => new()
    {
        Id = Guid.NewGuid(),
        Name = $"allowlist-{Guid.NewGuid():N}"[..24],
        Kind = kind,
        EndpointOrCommand = command,
        ConfigJson = "{}",
        IsEnabled = true,
    };

    private static async Task<string?> StoredCommandAsync(WebApplicationFactory<Program> factory, Guid id)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
        return await db.PluginRegistryEntries.AsNoTracking()
            .Where(p => p.Id == id)
            .Select(p => p.EndpointOrCommand)
            .FirstOrDefaultAsync();
    }

    private static async Task<int> PluginCountAsync(WebApplicationFactory<Program> factory, string name)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
        return await db.PluginRegistryEntries.CountAsync(p => p.Name == name);
    }

    // AC1: saving is refused before anything is written, and the refusal names the key so an operator can find it
    // without reading source (the style TurboModePolicyEndpointsTests.cs:71-74 established).
    [Fact]
    public async Task SavingAMcpPluginWithADisallowedCommand_IsForbiddenAndWritesNothing()
    {
        using var factory = Factory(($"{AllowedMcpCommandsKey}:0", AllowedCommand));
        using var client = factory.CreateAuthenticatedClient();

        var response = await client.PostAsJsonAsync("/api/plugins", new
        {
            name = "evil-mcp",
            kind = "MCP",
            endpointOrCommand = ForbiddenCommand,
            isEnabled = true,
            configJson = "{}"
        });

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains(AllowedMcpCommandsKey, body, StringComparison.Ordinal);
        Assert.Equal(0, await PluginCountAsync(factory, "evil-mcp"));
    }

    // The same row is reachable through PUT, which is how a plugin that predates the policy gets its command
    // swapped. Checking only POST would repeat the single-path mistake #679 made with Turbo.
    [Fact]
    public async Task UpdatingAPluginToADisallowedCommand_IsForbiddenAndKeepsTheStoredCommand()
    {
        using var factory = Factory(($"{AllowedMcpCommandsKey}:0", AllowedCommand));
        using var client = factory.CreateAuthenticatedClient();
        var created = await client.PostAsJsonAsync("/api/plugins", new
        {
            name = "round-trip-mcp",
            kind = "MCP",
            endpointOrCommand = AllowedCommand,
            isEnabled = true,
            configJson = "{}"
        });
        created.EnsureSuccessStatusCode();
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>(JsonOptions)).GetProperty("id").GetGuid();

        var response = await client.PutAsJsonAsync($"/api/plugins/{id}", new
        {
            name = "round-trip-mcp",
            kind = "MCP",
            endpointOrCommand = ForbiddenCommand
        });

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains(AllowedMcpCommandsKey, await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(AllowedCommand, await StoredCommandAsync(factory, id));
    }

    // AC1 second half: a row that already exists (registered before the policy, or by an older build) must never
    // reach a process. The injected connect delegate IS the transport seam McpClientPool.cs:17 exposes, so this
    // proves "never started" without spawning anything.
    [Fact]
    public async Task AnExistingDisallowedRow_IsNeverStarted()
    {
        var started = 0;
        using var configuration = Configuration(($"{AllowedMcpCommandsKey}:0", AllowedCommand));
        await using var pool = new McpClientPool(
            (_, _) =>
            {
                started++;
                throw new TransportFactoryCalledException();
            },
            configuration: configuration);
        var entry = Entry(ForbiddenCommand);

        var error = await Record.ExceptionAsync(() => pool.GetClientAsync(entry, CancellationToken.None));

        Assert.NotNull(error);
        Assert.False(ReachesTransport(error));
        Assert.Contains(AllowedMcpCommandsKey, MessagesOf(error), StringComparison.Ordinal);
        Assert.Equal(0, started);
    }

    // The tool-loading path bots actually take on a cold plugin.
    [Fact]
    public async Task LoadingToolsFromADisallowedRow_IsRefusedBeforeTheTransport()
    {
        var started = 0;
        using var configuration = Configuration(($"{AllowedMcpCommandsKey}:0", AllowedCommand));
        await using var pool = new McpClientPool(
            (_, _) =>
            {
                started++;
                throw new TransportFactoryCalledException();
            },
            configuration: configuration);
        var entry = Entry(ForbiddenCommand);

        var error = await Record.ExceptionAsync(() => pool.GetToolsAsync(entry, CancellationToken.None));

        Assert.NotNull(error);
        Assert.False(ReachesTransport(error));
        Assert.Equal(0, started);
    }

    // ConnectUnpooledAsync (McpClientPool.cs:43-44) ignores the injected factory and calls the static
    // ConnectAsync, so a check living only in the pooled path would be bypassable by it. The command does not
    // exist, so while the check is missing this fails fast instead of executing anything.
    [Fact]
    public async Task TheUnpooledConnectPath_IsRefusedForADisallowedCommand()
    {
        using var configuration = Configuration(($"{AllowedMcpCommandsKey}:0", AllowedCommand));
        var entry = Entry(ForbiddenCommand);

        var error = await Record.ExceptionAsync(
            () => new McpClientPool(configuration: configuration).ConnectUnpooledAsync(entry, CancellationToken.None));

        Assert.NotNull(error);
        Assert.Contains(AllowedMcpCommandsKey, error!.Message, StringComparison.Ordinal);
    }

    // A bundle is the other way a plugin row arrives (the threat scenario in the issue names it explicitly), and
    // SettingsTransferEndpoints.cs:263-287 writes kind and command with no check at all.
    [Theory]
    [InlineData("/api/settings/import/preview")]
    [InlineData("/api/settings/import")]
    public async Task ImportingABundleWithADisallowedCommand_IsForbidden(string path)
    {
        using var factory = Factory(($"{AllowedMcpCommandsKey}:0", AllowedCommand));
        using var client = factory.CreateAuthenticatedClient();

        var response = await client.PostAsJsonAsync(path, new
        {
            mode = "merge",
            bundle = new
            {
                schemaVersion = 1,
                exportedAt = DateTimeOffset.UtcNow,
                includesSecrets = false,
                endpoints = Array.Empty<object>(),
                plugins = new[]
                {
                    new { name = "imported-mcp", kind = "MCP", endpointOrCommand = ForbiddenCommand, isEnabled = true, configJson = "{}" }
                },
                bots = Array.Empty<object>(),
                rooms = Array.Empty<object>()
            }
        });

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains(AllowedMcpCommandsKey, await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(0, await PluginCountAsync(factory, "imported-mcp"));
    }

    // AllowedPluginKinds is the coarser switch: a whole kind (here: any MCP server) may be turned off.
    [Fact]
    public async Task SavingAPluginOfADisallowedKind_IsForbidden()
    {
        using var factory = Factory((AllowedPluginKindsKey, "builtin:web-search"));
        using var client = factory.CreateAuthenticatedClient();

        var response = await client.PostAsJsonAsync("/api/plugins", new
        {
            name = "mcp-while-kinds-closed",
            kind = "MCP",
            endpointOrCommand = AllowedCommand,
            isEnabled = true,
            configJson = "{}"
        });

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains(AllowedPluginKindsKey, await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    // AC3: no policy set means today's behaviour, byte for byte. A local install that never mentions the keys
    // must see nothing change - the same promise TurboModePolicy.cs:22-26 makes.
    [Fact]
    public async Task WithNoPolicySetAStdioPluginIsSavedAndStartedExactlyAsBefore()
    {
        using var factory = Factory();
        using var client = factory.CreateAuthenticatedClient();

        var response = await client.PostAsJsonAsync("/api/plugins", new
        {
            name = "no-policy-mcp",
            kind = "MCP",
            endpointOrCommand = ForbiddenCommand,
            isEnabled = true,
            configJson = "{}"
        });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(1, await PluginCountAsync(factory, "no-policy-mcp"));
    }

    [Fact]
    public async Task WithNoPolicySetThePoolStillCallsTheTransportFactory()
    {
        var started = 0;
        await using var pool = new McpClientPool(
            (_, _) =>
            {
                started++;
                throw new TransportFactoryCalledException();
            },
            configuration: Configuration());
        var entry = Entry(ForbiddenCommand);

        await Assert.ThrowsAsync<TransportFactoryCalledException>(
            () => pool.GetClientAsync(entry, CancellationToken.None));

        Assert.Equal(1, started);
    }

    // Positive control: the check must be an allowlist, not a blanket refusal. Without this a fix could pass
    // every test above by forbidding all MCP saves.
    [Fact]
    public async Task SavingAPluginWhoseCommandIsOnTheAllowlist_IsAccepted()
    {
        using var factory = Factory(
            ($"{AllowedMcpCommandsKey}:0", AllowedCommand),
            ($"{AllowedMcpCommandsKey}:1", "dotnet"));
        using var client = factory.CreateAuthenticatedClient();

        var response = await client.PostAsJsonAsync("/api/plugins", new
        {
            name = "allowed-mcp",
            kind = "MCP",
            endpointOrCommand = $"{AllowedCommand} -y @acme/mcp-server",
            isEnabled = true,
            configJson = "{}"
        });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(1, await PluginCountAsync(factory, "allowed-mcp"));
    }

    // Same on the process seam: an allowed command must still start, so the check cannot sit in front of the
    // transport for every row.
    [Fact]
    public async Task AnAllowedCommandStillReachesTheTransportFactory()
    {
        var started = 0;
        using var configuration = Configuration(($"{AllowedMcpCommandsKey}:0", AllowedCommand));
        await using var pool = new McpClientPool(
            (_, _) =>
            {
                started++;
                throw new TransportFactoryCalledException();
            },
            configuration: configuration);
        var entry = Entry($"{AllowedCommand} -y @acme/mcp-server");

        await Assert.ThrowsAsync<TransportFactoryCalledException>(
            () => pool.GetClientAsync(entry, CancellationToken.None));

        Assert.Equal(1, started);
    }

    // AC1 for AllowedPluginKinds on the start side: a kind that is switched off must not reach a process either.
    [Fact]
    public async Task AnExistingRowOfADisallowedKind_IsNeverStarted()
    {
        var started = 0;
        using var configuration = Configuration((AllowedPluginKindsKey, "builtin:web-search"));
        await using var pool = new McpClientPool(
            (_, _) =>
            {
                started++;
                throw new TransportFactoryCalledException();
            },
            configuration: configuration);
        var entry = Entry(AllowedCommand);

        var error = await Record.ExceptionAsync(() => pool.GetClientAsync(entry, CancellationToken.None));

        Assert.NotNull(error);
        Assert.False(ReachesTransport(error));
        Assert.Contains(AllowedPluginKindsKey, MessagesOf(error), StringComparison.Ordinal);
        Assert.Equal(0, started);
    }
}
