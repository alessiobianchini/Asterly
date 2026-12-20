using System.Text.Json;
using Asterly.Api.Data;
using Asterly.Api.Plugins;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace Asterly.Api.Tests;

public class McpResilienceTests
{
    [Fact]
    public async Task ConnectionTest_WhenServerDoesNotRespond_ReportsTimeout()
    {
        await using var server = await StartServerAsync(hangInitialize: true);
        var provider = new McpPluginProvider();
        var entry = new PluginRegistryEntry { Name = "test", EndpointOrCommand = Address(server) };

        var result = await provider.TestConnectionAsync(entry, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(15));

        Assert.False(result.Ok);
        Assert.Contains("timed out", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ToolDiscovery_WhenServerDoesNotRespond_ReportsTimeout()
    {
        await using var server = await StartServerAsync(hangInitialize: true);
        var provider = new McpPluginProvider();
        var entry = new PluginRegistryEntry { Name = "slow server", EndpointOrCommand = Address(server) };

        var error = await Assert.ThrowsAsync<TimeoutException>(() =>
            provider.PreloadAsync(entry, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(15)));

        Assert.Contains("slow server", error.Message);
        Assert.Contains("timed out", error.Message);
    }

    [Fact]
    public async Task ToolDiscovery_EmptyEndpoint_IsReported()
    {
        var provider = new McpPluginProvider();
        var entry = new PluginRegistryEntry { Name = "unconfigured", EndpointOrCommand = "" };

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => provider.PreloadAsync(entry, CancellationToken.None));

        Assert.Contains("unconfigured", error.Message);
        Assert.Contains("endpoint or command", error.Message);
    }

    [Fact]
    public async Task ToolCall_WhenServerDoesNotRespond_TimesOutWithoutRepeatingWrite()
    {
        var calls = 0;
        await using var server = await StartServerAsync(onToolCall: () => Interlocked.Increment(ref calls));
        var provider = new McpPluginProvider();
        var entry = new PluginRegistryEntry { Name = "test", EndpointOrCommand = Address(server) };
        await provider.PreloadAsync(entry, CancellationToken.None);
        var function = Assert.IsAssignableFrom<AIFunction>(Assert.Single(provider.CreateTools(entry, ApprovalPolicy.CriticalOnly)));

        var error = await Assert.ThrowsAsync<TimeoutException>(() =>
            function.InvokeAsync(new AIFunctionArguments()).AsTask().WaitAsync(TimeSpan.FromSeconds(40)));

        Assert.Contains("timed out", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("outcome is unknown", error.Message);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task ConnectionTest_CallerCancellation_IsPropagated()
    {
        await using var server = await StartServerAsync(hangInitialize: true);
        var provider = new McpPluginProvider();
        var entry = new PluginRegistryEntry { Name = "test", EndpointOrCommand = Address(server) };
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.TestConnectionAsync(entry, cts.Token));
    }

    [Fact]
    public async Task ToolCall_ServerReportsError_IsNotReportedAsSuccess()
    {
        await using var server = await StartServerAsync(toolError: true);
        var provider = new McpPluginProvider();
        var entry = new PluginRegistryEntry { Name = "test", EndpointOrCommand = Address(server) };
        await provider.PreloadAsync(entry, CancellationToken.None);
        var function = Assert.IsAssignableFrom<AIFunction>(Assert.Single(provider.CreateTools(entry, ApprovalPolicy.CriticalOnly)));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            function.InvokeAsync(new AIFunctionArguments()).AsTask());

        Assert.Contains("write", error.Message);
        Assert.Contains("server failure", error.Message);
    }

    private static string Address(WebApplication app) =>
        app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();

    private static async Task<WebApplication> StartServerAsync(bool hangInitialize = false, Action? onToolCall = null, bool toolError = false)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        app.MapPost("/", async (HttpContext context) =>
        {
            using var request = await JsonDocument.ParseAsync(context.Request.Body);
            var root = request.RootElement;
            var method = root.GetProperty("method").GetString();
            if (method == "server/discover")
            {
                await context.Response.WriteAsJsonAsync(new
                {
                    jsonrpc = "2.0",
                    id = root.GetProperty("id").Clone(),
                    error = new { code = -32601, message = "Method not found" }
                });
                return;
            }
            if (method == "notifications/initialized")
            {
                context.Response.StatusCode = 202;
                return;
            }

            if ((method == "initialize" && hangInitialize) || (method == "tools/call" && !toolError))
            {
                if (method == "tools/call") onToolCall?.Invoke();
                await Task.Delay(Timeout.InfiniteTimeSpan, context.RequestAborted);
                return;
            }

            object result = method switch
            {
                "initialize" => new
                {
                    protocolVersion = "2025-03-26",
                    capabilities = new { tools = new { } },
                    serverInfo = new { name = "test", version = "1" }
                },
                "tools/list" => new
                {
                    tools = new[] { new { name = "write", inputSchema = new { type = "object" } } }
                },
                "tools/call" => new
                {
                    isError = true,
                    content = new[] { new { type = "text", text = "server failure" } }
                },
                _ => throw new InvalidOperationException($"Unexpected MCP method: {method}")
            };
            await context.Response.WriteAsJsonAsync(new { jsonrpc = "2.0", id = root.GetProperty("id").Clone(), result });
        });
        await app.StartAsync();
        return app;
    }
}
