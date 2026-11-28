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
            return [];
        }

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            return LoadToolsAsync(entry, bot, cts.Token).GetAwaiter().GetResult();
        }
        catch
        {
            // Keep chat runs resilient if an optional external MCP server is temporarily unreachable.
            return [];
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
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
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
            await using var liveClient = await CreateClientAsync(entry, cancellationToken);
            var callResult = await liveClient.CallToolAsync(
                name,
                arguments,
                cancellationToken: cancellationToken);

            return JsonSerializer.Serialize(callResult.Content);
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

        var parts = target.Split(' ', StringSplitOptions.RemoveEmptyEntries);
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
                args.AddRange(extraArgs.Split(' ', StringSplitOptions.RemoveEmptyEntries));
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
}
