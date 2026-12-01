using System.Text.Json;
using MAFBot.Api.Data;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Client;

namespace MAFBot.Api.Plugins;

/// <summary>
/// Connects to external MCP servers (stdio or HTTP/SSE) and exposes their tools to bots.
/// </summary>
public sealed class McpPluginProvider : IBotPluginProvider
{
    public const string PluginKind = "MCP";

    public string Kind => PluginKind;

    public IReadOnlyList<AITool> CreateTools(PluginRegistryEntry entry, BotDefinition bot)
    {
        if (string.IsNullOrWhiteSpace(entry.EndpointOrCommand))
        {
            throw new InvalidOperationException($"MCP server '{entry.Name}' has no endpoint or command. Check its plugin settings.");
        }

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            return LoadToolsAsync(entry, bot, cts.Token).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException ex)
        {
            throw new TimeoutException($"MCP server '{entry.Name}' timed out while loading tools. Check its connection and try again.", ex);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"Could not load tools from MCP server '{entry.Name}'. Check its connection and plugin settings: {SecretRedactor.Redact(ex.Message)}", ex);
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

            await using var client = await CreateClientAsync(entry, timeoutCts.Token);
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

    private static async Task<IReadOnlyList<AITool>> LoadToolsAsync(
        PluginRegistryEntry entry,
        BotDefinition bot,
        CancellationToken ct)
    {
        await using var client = await CreateClientAsync(entry, ct);
        var mcpTools = await client.ListToolsAsync(cancellationToken: ct);
        var result = new List<AITool>(mcpTools.Count);

        foreach (var mcpTool in mcpTools)
        {
            var proxy = new McpProxyAIFunction(
                mcpTool.Name,
                mcpTool.Description ?? $"Invokes MCP tool '{mcpTool.Name}' on '{entry.Name}'.",
                mcpTool.JsonSchema,
                entry);

            result.Add(bot.ApprovalPolicy == ApprovalPolicy.Always
                ? new ApprovalRequiredAIFunction(proxy)
                : proxy);
        }

        return result;
    }

    private sealed class McpProxyAIFunction(
        string name,
        string description,
        JsonElement jsonSchema,
        PluginRegistryEntry entry) : AIFunction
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
                await using var liveClient = await CreateClientAsync(entry, timeoutCts.Token);
                var callResult = await liveClient.CallToolAsync(
                    name,
                    arguments,
                    cancellationToken: timeoutCts.Token);

                if (callResult.IsError == true)
                {
                    throw new InvalidOperationException(SecretRedactor.Redact(JsonSerializer.Serialize(callResult.Content)));
                }

                return JsonSerializer.Serialize(callResult.Content);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException ex)
            {
                throw new TimeoutException(
                    $"MCP tool '{name}' timed out. Its outcome is unknown; check the server before retrying.", ex);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"MCP tool '{name}' failed: {SecretRedactor.Redact(ex.Message)}", ex);
            }
        }
    }

    private static async Task<McpClient> CreateClientAsync(PluginRegistryEntry entry, CancellationToken ct)
    {
        var target = entry.EndpointOrCommand.Trim();
        if (Uri.TryCreate(target, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            var transport = new HttpClientTransport(new HttpClientTransportOptions
            {
                Endpoint = uri,
                Name = entry.Name
            });
            return await McpClient.CreateAsync(transport, cancellationToken: ct);
        }

        var parts = SplitCommandLine(target);
        if (parts.Count == 0)
        {
            throw new InvalidOperationException("MCP command cannot be empty.");
        }
        var cmd = parts[0];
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
                args.AddRange(SplitCommandLine(extraArgs));
            }
        }

        var stdio = new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = entry.Name,
            Command = cmd,
            Arguments = args
        });
        return await McpClient.CreateAsync(stdio, cancellationToken: ct);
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
}
