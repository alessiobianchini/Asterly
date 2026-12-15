using System.Net;
using Asterly.Api.Plugins;
using Microsoft.Extensions.Logging;

namespace Asterly.Api.Tests;

/// <summary>
/// #281: the hop-walk in <see cref="SafeEndpointClient"/> only compared hosts, so https to http on the same host,
/// or a port change, was followed with the provider credentials in the client's default headers. Decision 0003:
/// replay only same-origin hops or an http to https upgrade, refuse the rest and log it without the target.
/// </summary>
public class SafeEndpointClientOriginTests
{
    [Theory]
    [InlineData("https://8.8.8.8/api", "http://8.8.8.8/api")]
    [InlineData("https://8.8.8.8/api", "https://8.8.8.8:8443/api")]
    [InlineData("http://8.8.8.8/api", "http://8.8.8.8:8080/api")]
    public async Task RedirectThatChangesOrigin_IsRefusedAndNeverContacted(string start, string target)
    {
        var handler = new RedirectHandler(start, target);
        using var client = new HttpClient(handler);
        client.DefaultRequestHeaders.Add("Authorization", "Bearer secret-token");

        using var response = await SafeEndpointClient.GetAsync(client, start, CancellationToken.None);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal([start], handler.Requested);
    }

    [Theory]
    [InlineData("https://8.8.8.8/api", "https://8.8.8.8/api/v2")]
    [InlineData("http://8.8.8.8/api", "https://8.8.8.8/api")]
    public async Task SameOriginPathRedirectAndHttpsUpgrade_AreStillFollowed(string start, string target)
    {
        var handler = new RedirectHandler(start, target);
        using var client = new HttpClient(handler);

        using var response = await SafeEndpointClient.GetAsync(client, start, CancellationToken.None);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal([start, target], handler.Requested);
    }

    [Fact]
    public async Task Refusal_IsLoggedOnceWithTheOriginButNotTheTarget()
    {
        var log = new ListLogger();
        using var sink = SafeEndpointClient.UseSink(log);

        var handler = new RedirectHandler("https://8.8.8.8/api", "http://evil.internal:9999/steal?x=1");
        using var client = new HttpClient(handler);

        using var response = await SafeEndpointClient.GetAsync(client, "https://8.8.8.8/api", CancellationToken.None);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var line = Assert.Single(log.Lines);
        Assert.Contains("Refused a redirect from https://8.8.8.8:443", line);
        Assert.DoesNotContain("evil.internal", line);
        Assert.DoesNotContain("steal", line);
    }

    /// <summary>
    /// #649: the test above used to swap the process-wide <see cref="SafeEndpointClient.Logger"/>, which every host
    /// start reassigns (<c>AsterlyHost.cs:166</c>). A host boot in a parallel class therefore stole the log lines and
    /// left an empty collection. The clobber here reproduces that interference deterministically.
    /// </summary>
    [Fact]
    public async Task Refusal_IsStillLoggedWhenAnotherFlowReassignsTheSink()
    {
        var log = new ListLogger();
        var hijacked = new ListLogger();
        var previous = SafeEndpointClient.Logger;
        try
        {
            using var sink = SafeEndpointClient.UseSink(log);

            await Task.Run(() => SafeEndpointClient.Logger = hijacked);

            var handler = new RedirectHandler("https://8.8.8.8/api", "http://evil.internal:9999/steal?x=1");
            using var client = new HttpClient(handler);

            using var response = await SafeEndpointClient.GetAsync(client, "https://8.8.8.8/api", CancellationToken.None);

            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            var line = Assert.Single(log.Lines);
            Assert.Contains("Refused a redirect from https://8.8.8.8:443", line);
            Assert.DoesNotContain("evil.internal", line);
            Assert.Equal([], hijacked.Lines);
        }
        finally
        {
            SafeEndpointClient.Logger = previous;
        }
    }

    private sealed class RedirectHandler(string start, string target) : HttpMessageHandler
    {
        public List<string> Requested { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = request.RequestUri!.ToString();
            Requested.Add(url);
            if (url == new Uri(start).ToString())
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri(target);
                return Task.FromResult(redirect);
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }

    private sealed class ListLogger : ILogger
    {
        public List<string> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Add(formatter(state, exception));
    }
}
