using System.Net;
using System.Net.Http;
using Asterly.Api.Agents;
using Asterly.Api.Data;
using Asterly.Api.Endpoints;
using Asterly.Api.Plugins;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Data.Sqlite;

namespace Asterly.Api.Tests;

public sealed class NetworkProxyTests
{
    private sealed class CapturingHandlerBuilderFilter : IHttpMessageHandlerBuilderFilter
    {
        public Dictionary<string, HttpMessageHandler> PrimaryHandlers { get; } = new(StringComparer.Ordinal);

        public Action<HttpMessageHandlerBuilder> Configure(Action<HttpMessageHandlerBuilder> next) =>
            builder =>
            {
                next(builder);
                PrimaryHandlers[builder.Name ?? string.Empty] = builder.PrimaryHandler;
            };
    }

    [Fact]
    public async Task Named_clients_use_default_proxy_credentials_when_enabled()
    {
        var (app, handlers, root) = await BuildHostAsync(new Dictionary<string, string?>
        {
            ["Network:Proxy:UseDefaultCredentials"] = "true"
        });

        try
        {
            var clientFactory = app.Services.GetRequiredService<IHttpClientFactory>();
            foreach (var name in new[]
            {
                string.Empty,
                LlmEndpointsApi.DiscoveryHttpClientName,
                SafeEndpointClient.ClientName,
                Observability.HealthProbeClientName,
                nameof(MultiProviderLlmClientFactory)
            })
            {
                using var client = clientFactory.CreateClient(name);
                var handler = Assert.IsType<SocketsHttpHandler>(handlers.PrimaryHandlers[name]);
                Assert.Same(CredentialCache.DefaultCredentials, handler.DefaultProxyCredentials);
            }
        }
        finally
        {
            await app.DisposeAsync();
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Default_proxy_credentials_are_enabled_only_by_default_on_windows()
    {
        var (app, handlers, root) = await BuildHostAsync(new Dictionary<string, string?>());

        try
        {
            var clientFactory = app.Services.GetRequiredService<IHttpClientFactory>();
            foreach (var name in new[]
            {
                string.Empty,
                LlmEndpointsApi.DiscoveryHttpClientName,
                SafeEndpointClient.ClientName,
                Observability.HealthProbeClientName,
                nameof(MultiProviderLlmClientFactory)
            })
            {
                using var client = clientFactory.CreateClient(name);
                var handler = Assert.IsType<SocketsHttpHandler>(handlers.PrimaryHandlers[name]);
                Assert.Same(
                    OperatingSystem.IsWindows() ? CredentialCache.DefaultCredentials : null,
                    handler.DefaultProxyCredentials);
            }
        }
        finally
        {
            await app.DisposeAsync();
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Explicit_proxy_url_is_used_with_credentials_only_on_the_proxy()
    {
        const string proxyUrl = "http://proxy.example.test:8080";
        var (app, handlers, root) = await BuildHostAsync(new Dictionary<string, string?>
        {
            ["Network:Proxy:UseDefaultCredentials"] = "true",
            ["Network:Proxy:Url"] = proxyUrl
        });

        try
        {
            var clientFactory = app.Services.GetRequiredService<IHttpClientFactory>();
            foreach (var name in new[]
            {
                string.Empty,
                LlmEndpointsApi.DiscoveryHttpClientName,
                SafeEndpointClient.ClientName,
                Observability.HealthProbeClientName,
                nameof(MultiProviderLlmClientFactory)
            })
            {
                using var client = clientFactory.CreateClient(name);
                var handler = Assert.IsType<SocketsHttpHandler>(handlers.PrimaryHandlers[name]);
                var proxy = Assert.IsType<WebProxy>(handler.Proxy);
                Assert.Equal(new Uri(proxyUrl), proxy.Address);
                Assert.Same(CredentialCache.DefaultCredentials, proxy.Credentials);
                Assert.Same(CredentialCache.DefaultCredentials, handler.DefaultProxyCredentials);
                Assert.Null(client.DefaultRequestHeaders.Authorization);
            }
        }
        finally
        {
            await app.DisposeAsync();
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Default_proxy_credentials_can_be_disabled()
    {
        var (app, handlers, root) = await BuildHostAsync(new Dictionary<string, string?>
        {
            ["Network:Proxy:UseDefaultCredentials"] = "false",
            ["Network:Proxy:Url"] = "http://proxy.example.test:8080"
        });

        try
        {
            var clientFactory = app.Services.GetRequiredService<IHttpClientFactory>();
            using var client = clientFactory.CreateClient(LlmEndpointsApi.DiscoveryHttpClientName);
            var handler = Assert.IsType<SocketsHttpHandler>(handlers.PrimaryHandlers[LlmEndpointsApi.DiscoveryHttpClientName]);
            var proxy = Assert.IsType<WebProxy>(handler.Proxy);

            Assert.Null(handler.DefaultProxyCredentials);
            Assert.Null(proxy.Credentials);
        }
        finally
        {
            await app.DisposeAsync();
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Mcp_client_pool_uses_host_proxy_configuration()
    {
        var (app, _, root) = await BuildHostAsync(new Dictionary<string, string?>
        {
            ["Network:Proxy:Url"] = "not a proxy URL"
        });

        try
        {
            var pool = app.Services.GetRequiredService<McpClientPool>();
            var entry = new PluginRegistryEntry
            {
                Name = "proxy test",
                Kind = McpPluginProvider.PluginKind,
                EndpointOrCommand = "http://127.0.0.1:1"
            };

            var error = await Assert.ThrowsAsync<InvalidOperationException>(
                () => pool.ConnectUnpooledAsync(entry, CancellationToken.None));
            Assert.Contains("Network:Proxy:Url", error.Message);
        }
        finally
        {
            await app.DisposeAsync();
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task<(WebApplication App, CapturingHandlerBuilderFilter Handlers, string Root)> BuildHostAsync(
        IDictionary<string, string?> settings)
    {
        var root = Path.Combine(Path.GetTempPath(), $"asterly-proxy-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var handlers = new CapturingHandlerBuilderFilter();
        var values = new Dictionary<string, string?>(settings, StringComparer.Ordinal)
        {
            ["ConnectionStrings:DefaultConnection"] = $"Data Source={Path.Combine(root, "test.db")}",
            ["DataProtection:KeysPath"] = Path.Combine(root, "keys")
        };

        try
        {
            var app = await AsterlyHost.BuildWebApplicationAsync(
                [],
                builder =>
                {
                    builder.Configuration.AddInMemoryCollection(values);
                    builder.Services.AddSingleton<IHttpMessageHandlerBuilderFilter>(handlers);
                },
                cancellationToken: default,
                machinePolicyRegistryValues: TestMachinePolicy.Absent);
            return (app, handlers, root);
        }
        catch
        {
            Directory.Delete(root, recursive: true);
            throw;
        }
    }
}
