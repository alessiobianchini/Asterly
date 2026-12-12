using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Asterly.Api.Tests;

/// <summary>
/// Plugin HTTP clients (GitHub, Jira, Azure DevOps, notifier, web search) come from the factory defaults in
/// ServiceDefaults: writes must never be retried automatically, reads may be.
/// </summary>
public class HttpResilienceDefaultsTests
{
    private sealed class CountingHandler(params HttpStatusCode[] statuses) : HttpMessageHandler
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var index = Interlocked.Increment(ref _calls) - 1;
            return Task.FromResult(new HttpResponseMessage(statuses[Math.Min(index, statuses.Length - 1)]));
        }
    }

    private static IHost BuildHost(CountingHandler handler)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.AddServiceDefaults();
        builder.Services.ConfigureHttpClientDefaults(http => http.ConfigurePrimaryHttpMessageHandler(() => handler));
        return builder.Build();
    }

    [Theory]
    [InlineData("POST")]
    [InlineData("PUT")]
    [InlineData("PATCH")]
    [InlineData("DELETE")]
    public async Task DefaultHttpClient_DoesNotRetryUnsafeMethods(string method)
    {
        var handler = new CountingHandler(HttpStatusCode.ServiceUnavailable);
        using var host = BuildHost(handler);
        var client = host.Services.GetRequiredService<IHttpClientFactory>().CreateClient("plugin");

        using var response = await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), "https://api.example.test/repos/o/r/issues"));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task DefaultHttpClient_StillRetriesSafeReads()
    {
        var handler = new CountingHandler(HttpStatusCode.ServiceUnavailable, HttpStatusCode.OK);
        using var host = BuildHost(handler);
        var client = host.Services.GetRequiredService<IHttpClientFactory>().CreateClient("plugin");

        using var response = await client.GetAsync("https://api.example.test/repos/o/r/issues");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, handler.Calls);
    }
}
