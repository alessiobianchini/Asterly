using System.Net;
using Asterly.Api.Agents;
using Asterly.Api.Data;
using Asterly.Api.Plugins;
using Microsoft.Extensions.AI;

namespace Asterly.Api.Tests;

/// <summary>
/// #256: #248 hardened model discovery only. The built-in plugin providers still send requests to an
/// operator-configured base URL with the DEFAULT HttpClient (WebSearchPluginProvider.cs:38 and :112,
/// NotifierPluginProvider.cs:37, Jira/GitHub/AzureDevOps), whose handler follows redirects on its own.
/// A configured endpoint that answers 302 -> 127.0.0.1 / 169.254.169.254 therefore gets fetched from
/// inside the API process and the internal body is handed back to the model as tool output.
///
/// The stub below mirrors that primitive faithfully: it chases redirects only when asked for the unnamed
/// (default) client, which is what production does today. A fix that routes providers through a
/// registered client with AllowAutoRedirect = false makes the 302 surface to provider code, where the
/// hop must be vetted - so these tests go red now and green after the fix, with no sleeps. A loopback
/// URL configured DIRECTLY by the operator must keep working (local Ollama / LM Studio / SearXNG; same
/// rule as ModelDiscoverySsrfTests).
/// </summary>
public class PluginProviderSsrfTests
{
    private const string InternalBody = """{"secret":"pwned-from-internal-network"}""";

    [Theory]
    [InlineData("http://127.0.0.1:8080/latest/meta-data/")]
    [InlineData("http://169.254.169.254/latest/meta-data/iam/security-credentials/")]
    [InlineData("http://10.0.0.5/admin")]
    public async Task WebSearchTool_ConfiguredBaseUrlRedirectingToPrivateAddress_NeverReturnsTheInternalBody(string redirectTarget)
    {
        var recorder = new ClientRecorder(url => url.Host.Equals("search.example", StringComparison.OrdinalIgnoreCase)
            ? Redirect(redirectTarget)
            : Ok(InternalBody));

        var tool = SearchTool(new WebSearchPluginProvider(recorder.Factory), "http://search.example");
        var output = await InvokeAsync(tool, ("query", "hello"));

        // (1) The private hop must never be contacted at all.
        Assert.DoesNotContain(recorder.Requested, uri => !uri.Host.Equals("search.example", StringComparison.OrdinalIgnoreCase));

        // (2) The internal payload must not reach the model.
        Assert.DoesNotContain("pwned-from-internal-network", output);

        // (3) A refused hop must be reported, not answered with the empty body of the raw 302.
        Assert.False(string.IsNullOrWhiteSpace(output),
            $"the tool must say why nothing was fetched; requested {string.Join(", ", recorder.Requested)}");
    }

    [Fact]
    public async Task WebSearchTool_LoopbackBaseUrlConfiguredDirectly_StillReturnsTheProviderBody()
    {
        var recorder = new ClientRecorder(_ => Ok("""{"results":[{"title":"local"}]}"""));

        var tool = SearchTool(new WebSearchPluginProvider(recorder.Factory), "http://127.0.0.1:8081");
        var output = await InvokeAsync(tool, ("query", "hello"));

        Assert.Contains("local", output);
        Assert.Single(recorder.Requested);
    }

    [Fact]
    public async Task NotifyWebhookTool_ConfiguredWebhookRedirectingToPrivateAddress_DoesNotReportSuccess()
    {
        var recorder = new ClientRecorder(url => url.Host.Equals("hooks.example", StringComparison.OrdinalIgnoreCase)
            ? Redirect("http://127.0.0.1:8080/admin")
            : Ok(InternalBody));

        var provider = new NotifierPluginProvider(recorder.Factory);
        var entry = new PluginRegistryEntry { Name = "hook", Kind = NotifierPluginProvider.PluginKind, EndpointOrCommand = "http://hooks.example/incoming" };
        var tool = Assert.IsAssignableFrom<AIFunction>(provider.CreateTools(entry, Bot().ApprovalPolicy).Single(t => t.Name == "notify_webhook"));

        var output = await InvokeAsync(tool, ("message", "deploy finished"), ("title", null));

        Assert.DoesNotContain(recorder.Requested, uri => !uri.Host.Equals("hooks.example", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain("sent", output, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task WebSearchConnectionTest_TransportFailure_DoesNotEchoTheExceptionMessage()
    {
        // WebSearchPluginProvider.cs:121 interpolates ex.Message into a string rendered in the settings
        // UI; transport messages carry the resolved host, port and internal path of the failed hop.
        const string transportDetail = "Connection refused [10.0.0.7:8080] over http://internal-metadata.corp/search";
        var recorder = new ClientRecorder(_ => throw new HttpRequestException(transportDetail));

        var result = await new WebSearchPluginProvider(recorder.Factory).TestConnectionAsync(
            new PluginRegistryEntry { Name = "ws", Kind = WebSearchPluginProvider.PluginKind, EndpointOrCommand = "http://search.example" },
            CancellationToken.None);

        Assert.False(result.Ok);
        Assert.DoesNotContain("10.0.0.7", result.Message);
        Assert.DoesNotContain("internal-metadata.corp", result.Message);
        Assert.DoesNotContain(transportDetail, result.Message);
    }

    /// <summary>
    /// The behavioural tests above can only see the bug while a provider asks the factory for the UNNAMED
    /// default client, because that is the client whose handler chases redirects. This guard pins the
    /// structural half of the fix so it cannot silently regress: no provider may use CreateClient().
    /// </summary>
    [Theory]
    [InlineData("Plugins", "WebSearchPluginProvider.cs")]
    [InlineData("Plugins", "NotifierPluginProvider.cs")]
    [InlineData("Plugins", "JiraPluginProvider.cs")]
    [InlineData("Plugins", "GitHubPluginProvider.cs")]
    [InlineData("Plugins", "AzureDevOpsPluginProvider.cs")]
    public void ProvidersNeverUseTheDefaultHttpClient(string folder, string fileName)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "Asterly.Api", folder, fileName);
        Assert.True(File.Exists(path), $"Expected repository file not found: {path}");

        var source = File.ReadAllText(path);
        Assert.True(
            !System.Text.RegularExpressions.Regex.IsMatch(source, @"httpClientFactory\s*\.\s*CreateClient\s*\(\s*\)"),
            $"{fileName} builds requests with the default HttpClient, which follows redirects inside its handler (#256): use the vetted named client.");
    }

    private static HttpResponseMessage Redirect(string target) =>
        new(HttpStatusCode.Found) { Headers = { Location = new Uri(target) } };

    private static HttpResponseMessage Ok(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body) };

    private static BotDefinition Bot() => new() { Name = "tester", ApprovalPolicy = ApprovalPolicy.None };

    private static AIFunction SearchTool(IBotPluginProvider provider, string baseUrl)
    {
        var entry = new PluginRegistryEntry
        {
            Name = "web",
            Kind = WebSearchPluginProvider.PluginKind,
            EndpointOrCommand = baseUrl,
            ConfigJson = """{"provider":"searxng","apiKey":""}"""
        };
        return Assert.IsAssignableFrom<AIFunction>(provider
            .CreateTools(entry, Bot().ApprovalPolicy)
            .Single(t => t.Name == "web_search"));
    }

    private static async Task<string> InvokeAsync(AIFunction tool, params (string Key, object? Value)[] arguments)
    {
        var args = new AIFunctionArguments(arguments.ToDictionary(a => a.Key, a => a.Value));
        // Reflection-created tools hand back the return value as a JsonElement, so read it as text
        // instead of asserting on the CLR wrapper type.
        var result = await tool.InvokeAsync(args);
        return result switch
        {
            null => string.Empty,
            string text => text,
            System.Text.Json.JsonElement json => json.ToString(),
            _ => throw new InvalidOperationException($"Unexpected tool result type {result.GetType()}.")
        };
    }

    /// <summary>
    /// Records the client NAME production asks for. The unnamed (default) client chases redirects inside
    /// its handler, exactly like SocketsHttpHandler defaults in production; a named client does not.
    /// </summary>
    private sealed class ClientRecorder(Func<Uri, HttpResponseMessage> respond)
    {
        public List<Uri> Requested { get; } = [];

        public List<string> ClientNames { get; } = [];

        public Func<Uri, HttpResponseMessage> Respond => respond;

        public IHttpClientFactory Factory => new NamingFactory(this);

        private sealed class NamingFactory(ClientRecorder owner) : IHttpClientFactory
        {
            public HttpClient CreateClient(string name)
            {
                lock (owner.Requested)
                {
                    owner.ClientNames.Add(name);
                }

                return new HttpClient(new ChasingHandler(owner, string.IsNullOrEmpty(name)));
            }
        }

        private sealed class ChasingHandler(ClientRecorder owner, bool followRedirects) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                var current = request.RequestUri!;
                for (var hop = 0; hop <= 5; hop++)
                {
                    lock (owner.Requested)
                    {
                        owner.Requested.Add(current);
                    }

                    var response = owner.Respond(current);
                    if (!followRedirects || !IsRedirect(response.StatusCode) || response.Headers.Location is not { } location)
                    {
                        return response;
                    }

                    response.Dispose();
                    current = location.IsAbsoluteUri ? location : new Uri(current, location);
                    await Task.Yield();
                }

                return new HttpResponseMessage(HttpStatusCode.GatewayTimeout);
            }

            private static bool IsRedirect(HttpStatusCode code) =>
                code is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther
                    or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect;
        }
    }
}
