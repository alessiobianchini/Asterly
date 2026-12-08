using System.Net;
using System.Text;

namespace MAFBot.Api.Plugins;

/// <summary>
/// HTTP access to an operator-configured endpoint (#256). Redirects are switched off on the handler, so the
/// 3xx chain is walked here instead of inside <see cref="System.Net.Http.SocketsHttpHandler"/>: the first hop is
/// the URL the operator typed and is trusted (a local SearXNG or Ollama is a supported configuration), while every
/// hop the operator never configured is vetted before anything connects to it. This closes the same primitive that
/// made model discovery reach internal addresses (#248) for the built-in plugin providers.
/// </summary>
internal static class SafeEndpointClient
{
    /// <summary>Name of the registered client whose handler does not follow redirects on its own.</summary>
    public const string ClientName = "mafbot-endpoint";

    /// <summary>Short body explaining a refused hop; providers surface it instead of an internal payload.</summary>
    public const string RefusalBody = SafeWebFetch.BlockedMessage;

    public static HttpClient Create(IHttpClientFactory httpClientFactory) => httpClientFactory.CreateClient(ClientName);

    public static Task<HttpResponseMessage> GetAsync(HttpClient client, string url, CancellationToken ct) =>
        SendOwnedAsync(client, new HttpRequestMessage(HttpMethod.Get, url), ct);

    public static Task<HttpResponseMessage> GetAsync(HttpClient client, Uri url, CancellationToken ct) =>
        SendOwnedAsync(client, new HttpRequestMessage(HttpMethod.Get, url), ct);

    public static Task<HttpResponseMessage> PostAsync(HttpClient client, string url, HttpContent content, CancellationToken ct) =>
        SendOwnedAsync(client, new HttpRequestMessage(HttpMethod.Post, url) { Content = content }, ct);

    public static Task<HttpResponseMessage> PostAsync(HttpClient client, Uri url, HttpContent content, CancellationToken ct) =>
        SendOwnedAsync(client, new HttpRequestMessage(HttpMethod.Post, url) { Content = content }, ct);

    /// <summary>Overload that owns the request it created, so the provider call sites need no extra <c>using</c>.</summary>
    private static async Task<HttpResponseMessage> SendOwnedAsync(HttpClient client, HttpRequestMessage request, CancellationToken ct)
    {
        using (request)
        {
            return await SendAsync(client, request, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Sends <paramref name="request"/> and follows any GET redirect chain, refusing a hop that resolves to a
    /// private, loopback or link-local address. A redirect answering a POST/PUT is returned untouched rather than
    /// replayed: re-issuing it as a GET would silently drop the payload the caller asked to deliver.
    /// The caller keeps ownership of <paramref name="request"/> and of the returned response.
    /// </summary>
    public static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpRequestMessage request, CancellationToken ct)
    {
        // Only requests created by this method (hops after the first) are disposed here.
        HttpRequestMessage? owned = null;
        try
        {
            var current = request;
            for (var hop = 0; hop <= SafeWebFetch.MaxRedirects; hop++)
            {
                var response = await client.SendAsync(current, ct).ConfigureAwait(false);
                if (!IsRedirect(response.StatusCode) || response.Headers.Location is not { } location || !IsGet(current))
                {
                    return response;
                }

                using (response)
                {
                    var next = location.IsAbsoluteUri ? location : new Uri(current.RequestUri!, location);
                    if (next.Scheme != Uri.UriSchemeHttp && next.Scheme != Uri.UriSchemeHttps)
                    {
                        return Refusal(HttpStatusCode.BadRequest, "The endpoint redirected to a non-HTTP address, which is refused.");
                    }

                    if (WebSearchPluginProvider.IsPrivateOrLoopbackHost(next))
                    {
                        return Refusal(HttpStatusCode.Forbidden, RefusalBody);
                    }

                    // Providers carry their credentials in the client's default headers, which travel on every
                    // request that client sends. A same-host hop is what a redirect on the configured endpoint
                    // normally is; leaving the configured host would hand those credentials to whoever answers
                    // there, so such a redirect is refused instead of followed.
                    if (!string.Equals(next.Host, request.RequestUri!.Host, StringComparison.OrdinalIgnoreCase))
                    {
                        return Refusal(HttpStatusCode.Forbidden,
                            "The endpoint redirected to a different host, which is refused because the configured credentials would travel with it.");
                    }

                    owned?.Dispose();
                    current = owned = new HttpRequestMessage(HttpMethod.Get, next);
                }
            }

            return Refusal(HttpStatusCode.GatewayTimeout, "The endpoint redirected too many times.");
        }
        finally
        {
            owned?.Dispose();
        }
    }

    private static bool IsGet(HttpRequestMessage request) =>
        HttpMethods.Equals(request.Method, HttpMethod.Get) || HttpMethods.Equals(request.Method, HttpMethod.Head);

    private static bool IsRedirect(HttpStatusCode code) =>
        code is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect;

    private static HttpResponseMessage Refusal(HttpStatusCode statusCode, string reason) => new(statusCode)
    {
        ReasonPhrase = reason,
        Content = new StringContent(reason, Encoding.UTF8, "text/plain")
    };
}
