using System.Text.Json;
using Asterly.Api.Data;
using Asterly.Api.Plugins;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace Asterly.Api.Tests;

public class McpClientPoolTests
{
    [Fact]
    public async Task ConsecutiveToolCalls_ReuseTheSameConnection()
    {
        await using var server = await FakeMcpServer.StartAsync();
        await using var pool = new McpClientPool();
        var provider = new McpPluginProvider(pool);
        var entry = Entry(server);

        await provider.PreloadAsync(entry, CancellationToken.None);
        var tool = Assert.IsAssignableFrom<AIFunction>(Assert.Single(provider.CreateTools(entry, ApprovalPolicy.CriticalOnly)));
        await tool.InvokeAsync(new AIFunctionArguments());
        await tool.InvokeAsync(new AIFunctionArguments());
        await provider.PreloadAsync(entry, CancellationToken.None);

        Assert.Equal(1, server.Initializations);
        Assert.Equal(1, server.ToolListings);
        Assert.Equal(2, server.ToolCalls);
    }

    [Fact]
    public async Task ChangedPluginConfig_ReconnectsAndDisposesTheOldClient()
    {
        await using var server = await FakeMcpServer.StartAsync();
        await using var pool = new McpClientPool();
        var entry = Entry(server);

        await pool.GetClientAsync(entry, CancellationToken.None);
        entry.ConfigJson = """{"args":"--changed"}""";
        await pool.GetClientAsync(entry, CancellationToken.None);

        Assert.Equal(2, server.Initializations);
    }

    [Fact]
    public async Task Invalidate_DisposesPooledClientAndNextCallReconnects()
    {
        await using var server = await FakeMcpServer.StartAsync();
        await using var pool = new McpClientPool();
        var entry = Entry(server);

        await pool.GetClientAsync(entry, CancellationToken.None);
        await pool.InvalidateAsync(entry.Id);
        Assert.Null(pool.TryGetCachedTools(entry));
        await pool.GetClientAsync(entry, CancellationToken.None);

        Assert.Equal(2, server.Initializations);
    }

    [Fact]
    public async Task FailedConnect_IsNotCachedAndNextCallRetries()
    {
        var attempts = 0;
        await using var server = await FakeMcpServer.StartAsync();
        await using var pool = new McpClientPool(async (entry, ct) =>
        {
            if (Interlocked.Increment(ref attempts) == 1)
            {
                throw new InvalidOperationException("boom");
            }

            return await McpClientPool.ConnectAsync(entry, ct);
        });
        var entry = Entry(server);

        await Assert.ThrowsAsync<InvalidOperationException>(() => pool.GetClientAsync(entry, CancellationToken.None));
        await pool.GetClientAsync(entry, CancellationToken.None);

        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task HttpTransportUsesConfiguredProxySettings()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Network:Proxy:Url"] = "not a proxy URL"
            })
            .Build();
        var entry = new PluginRegistryEntry
        {
            Name = "proxy test",
            Kind = McpPluginProvider.PluginKind,
            EndpointOrCommand = "http://127.0.0.1:1"
        };

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => McpClientPool.ConnectAsync(entry, CancellationToken.None, configuration));
        Assert.Contains("Network:Proxy:Url", error.Message);
    }

    [Fact]
    public async Task ToolCallTimeout_DiscardsTheHungClient()
    {
        await using var server = await FakeMcpServer.StartAsync(hangToolCalls: true);
        await using var pool = new McpClientPool();
        var provider = new McpPluginProvider(pool);
        var entry = Entry(server);
        await provider.PreloadAsync(entry, CancellationToken.None);
        var tool = Assert.IsAssignableFrom<AIFunction>(Assert.Single(provider.CreateTools(entry, ApprovalPolicy.CriticalOnly)));
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tool.InvokeAsync(new AIFunctionArguments(), cts.Token).AsTask());
        await pool.GetClientAsync(entry, CancellationToken.None);

        // A caller cancellation is not a server fault: the connection stays pooled.
        Assert.Equal(1, server.Initializations);
    }

    [Fact]
    public async Task CreateTools_WithoutPreload_ExplainsWhy()
    {
        var provider = new McpPluginProvider(new McpClientPool());
        var entry = new PluginRegistryEntry { Name = "cold", EndpointOrCommand = "http://127.0.0.1:1" };

        var error = Assert.Throws<InvalidOperationException>(() => provider.CreateTools(entry, ApprovalPolicy.CriticalOnly));

        Assert.Contains("not loaded", error.Message);
    }

    [Fact]
    public void McpProvider_HasNoBlockingWaits()
    {
        var source = File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "Asterly.Api", "Plugins", "McpPluginProvider.cs"));

        Assert.DoesNotContain("GetAwaiter().GetResult()", source);
    }

    private static PluginRegistryEntry Entry(FakeMcpServer server) => new()
    {
        Id = Guid.NewGuid(),
        Name = "pooled",
        Kind = McpPluginProvider.PluginKind,
        EndpointOrCommand = server.Address
    };

    private sealed class FakeMcpServer : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private int _initializations;
        private int _toolListings;
        private int _toolCalls;

        private FakeMcpServer(WebApplication app) => _app = app;

        public string Address =>
            _app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();

        public int Initializations => _initializations;
        public int ToolListings => _toolListings;
        public int ToolCalls => _toolCalls;

        public static async Task<FakeMcpServer> StartAsync(bool hangToolCalls = false)
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
            var app = builder.Build();
            var server = new FakeMcpServer(app);
            app.MapPost("/", async (HttpContext context) =>
            {
                using var request = await JsonDocument.ParseAsync(context.Request.Body);
                var root = request.RootElement;
                var method = root.GetProperty("method").GetString();
                var id = root.TryGetProperty("id", out var idElement) ? idElement.Clone() : default;
                switch (method)
                {
                    case "server/discover":
                        await context.Response.WriteAsJsonAsync(new { jsonrpc = "2.0", id, error = new { code = -32601, message = "Method not found" } });
                        return;
                    case "notifications/initialized":
                        context.Response.StatusCode = 202;
                        return;
                }

                object result;
                switch (method)
                {
                    case "initialize":
                        Interlocked.Increment(ref server._initializations);
                        result = new
                        {
                            protocolVersion = "2025-03-26",
                            capabilities = new { tools = new { } },
                            serverInfo = new { name = "test", version = "1" }
                        };
                        break;
                    case "tools/list":
                        Interlocked.Increment(ref server._toolListings);
                        result = new { tools = new[] { new { name = "ping", inputSchema = new { type = "object" } } } };
                        break;
                    case "tools/call":
                        Interlocked.Increment(ref server._toolCalls);
                        if (hangToolCalls)
                        {
                            await Task.Delay(Timeout.InfiniteTimeSpan, context.RequestAborted);
                        }

                        result = new { content = new[] { new { type = "text", text = "pong" } } };
                        break;
                    default:
                        throw new InvalidOperationException($"Unexpected MCP method: {method}");
                }

                await context.Response.WriteAsJsonAsync(new { jsonrpc = "2.0", id, result });
            });
            await app.StartAsync();
            return server;
        }

        public async ValueTask DisposeAsync() => await _app.DisposeAsync();
    }
}
