using System.Text.Json;
using Asterly.Api.Data;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Client;

namespace Asterly.Api.Plugins;

/// <summary>
/// Connects to external MCP servers (stdio or HTTP/SSE) and exposes their tools to bots.
/// </summary>
public sealed class McpPluginProvider(McpClientPool? pool = null) : IBotPluginProvider, IAsyncToolPreloader
{
    public const string PluginKind = "MCP";

    private readonly McpClientPool _pool = pool ?? new McpClientPool();

    public string Kind => PluginKind;

    /// <summary>Connects to the server (or reuses the pooled connection) and caches its tool list for <see cref="CreateTools"/>.</summary>
    public async Task PreloadAsync(PluginRegistryEntry entry, CancellationToken ct)
    {
        RequireTarget(entry);
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(10));
            await _pool.GetToolsAsync(entry, cts.Token);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            await _pool.InvalidateAsync(entry);
            throw new TimeoutException($"MCP server '{entry.Name}' timed out while loading tools. Check its connection and try again.", ex);
        }
        catch (Exception ex)
        {
            await _pool.InvalidateAsync(entry);
            throw new InvalidOperationException(
                $"Could not load tools from MCP server '{entry.Name}'. Check its connection and plugin settings: {SecretRedactor.Redact(ex.Message)}", ex);
        }
    }

    public IReadOnlyList<AITool> CreateTools(PluginRegistryEntry entry, ApprovalPolicy approvalPolicy)
    {
        RequireTarget(entry);
        var mcpTools = _pool.TryGetCachedTools(entry)
            ?? throw new InvalidOperationException($"Tools of MCP server '{entry.Name}' are not loaded yet. Preload them before creating the agent.");

        var result = new List<AITool>(mcpTools.Count);
        foreach (var mcpTool in mcpTools)
        {
            var proxy = new McpProxyAIFunction(
                mcpTool.Name,
                mcpTool.Description ?? $"Invokes MCP tool '{mcpTool.Name}' on '{entry.Name}'.",
                mcpTool.JsonSchema,
                entry,
                _pool);

            result.Add(approvalPolicy == ApprovalPolicy.Always
                ? new ApprovalRequiredAIFunction(proxy)
                : proxy);
        }

        return result;
    }

    private static void RequireTarget(PluginRegistryEntry entry)
    {
        if (string.IsNullOrWhiteSpace(entry.EndpointOrCommand))
        {
            throw new InvalidOperationException($"MCP server '{entry.Name}' has no endpoint or command. Check its plugin settings.");
        }
    }

    public async Task<PluginTestResult> TestConnectionAsync(PluginRegistryEntry entry, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(entry.EndpointOrCommand))
        {
            return new PluginTestResult(false, "MCP endpoint or command is required.");
        }

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));

            await using var client = await _pool.ConnectUnpooledAsync(entry, timeoutCts.Token);
            var tools = await client.ListToolsAsync(cancellationToken: timeoutCts.Token);
            var names = tools.Select(t => t.Name).Take(5);
            return new PluginTestResult(true, $"Connected to MCP server ({tools.Count} tools: {string.Join(", ", names)}).");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new PluginTestResult(false, "MCP connection timed out.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new PluginTestResult(false, $"MCP connection failed: {ex.Message}");
        }
    }

    private sealed class McpProxyAIFunction(
        string name,
        string description,
        JsonElement jsonSchema,
        PluginRegistryEntry entry,
        McpClientPool pool) : AIFunction
    {
        public override string Name => name;
        public override string Description => description;
        public override JsonElement JsonSchema => jsonSchema;

        protected override async ValueTask<object?> InvokeCoreAsync(
            AIFunctionArguments arguments,
            CancellationToken cancellationToken)
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(30));

            try
            {
                var liveClient = await pool.GetClientAsync(entry, timeoutCts.Token);
                var callResult = await liveClient.CallToolAsync(
                    name,
                    arguments,
                    cancellationToken: timeoutCts.Token);

                if (callResult.IsError == true)
                {
                    throw new ToolReportedError(SecretRedactor.Redact(JsonSerializer.Serialize(callResult.Content)));
                }

                return JsonSerializer.Serialize(callResult.Content);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException ex)
            {
                await pool.InvalidateAsync(entry); // a hung server must not be reused
                throw new TimeoutException(
                    $"MCP tool '{name}' timed out. Its outcome is unknown; check the server before retrying.", ex);
            }
            catch (Exception ex)
            {
                if (ex is not ToolReportedError)
                {
                    await pool.InvalidateAsync(entry); // transport failure: reconnect on the next call
                }

                throw new InvalidOperationException($"MCP tool '{name}' failed: {SecretRedactor.Redact(ex.Message)}", ex);
            }
        }
    }

    public static List<string> SplitCommandLine(string input)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(input))
        {
            return result;
        }

        var current = new System.Text.StringBuilder();
        char? quoteChar = null;

        foreach (var ch in input)
        {
            if (quoteChar.HasValue)
            {
                if (ch == quoteChar.Value)
                {
                    quoteChar = null;
                }
                else
                {
                    current.Append(ch);
                }
                continue;
            }

            if (ch == '"' || ch == '\'')
            {
                quoteChar = ch;
            }
            else if (char.IsWhiteSpace(ch))
            {
                if (current.Length > 0)
                {
                    result.Add(current.ToString());
                    current.Clear();
                }
            }
            else
            {
                current.Append(ch);
            }
        }

        if (current.Length > 0)
        {
            result.Add(current.ToString());
        }

        return result;
    }

    private sealed class ToolReportedError(string message) : Exception(message);
}
