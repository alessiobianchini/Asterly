using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Asterly.Api.Plugins;

/// <summary>
/// Redirect vetting for the inference path (#261). The provider SDKs build these requests, so unlike #248/#256
/// there is no application-level call site that could walk the hops, and a bare <c>AllowAutoRedirect = false</c>
/// would break the same-origin redirects such an endpoint legitimately issues. <see cref="SocketsHttpHandler"/>
/// exposes no per-hop callback on this runtime (measured by reflection on net11.0: no OnRedirect property), so the
/// veto lives here instead: the inner handler is registered with redirects switched off, and this handler replays
/// each hop itself - after checking where it points.
///
/// Policy, same shape as <see cref="SafeEndpointClient"/>: the first hop is the URL the operator configured and is
/// trusted (a local Ollama or LM Studio is a supported configuration), while every hop the operator never typed is
/// refused if it resolves to a private, loopback or link-local address, or if it leaves the configured host - the
/// endpoint credential travels in the request headers, so moving hosts would move the key with it.
/// </summary>
internal sealed class EndpointRedirectPolicy : DelegatingHandler
{
    // #265: a veto has to be visible server-side, because the caller only ever sees the opaque SDK error that the
    // refused status turns into. The logger is optional by design: the static fallback client in
    // MultiProviderLlmClientFactory is built without a service provider, and the DI registration passes the real one.
    private readonly ILogger _logger;

    public EndpointRedirectPolicy(ILogger? logger = null) => _logger = logger ?? NullLogger.Instance;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        // A redirect replay has to send the body again, and a request stream can only be read once: the prompt JSON
        // is buffered here so every hop carries the same payload. The default handler sidesteps this by downgrading
        // the replay to GET (measured: POST then GET), which silently drops the body.
        byte[]? body = null;
        HttpContentHeaders? bodyHeaders = null;
        if (request.Content is not null)
        {
            body = await request.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            bodyHeaders = request.Content.Headers;
            request.Content = new ByteArrayContent(body);
            CopyContentHeaders(bodyHeaders, request.Content.Headers);
        }

        HttpRequestMessage? owned = null;

        try
        {
            var current = request;
            for (var hop = 0; hop <= SafeWebFetch.MaxRedirects; hop++)
            {
                var response = await base.SendAsync(current, ct).ConfigureAwait(false);
                if (!IsRedirect(response.StatusCode) || response.Headers.Location is not { } location)
                {
                    return response;
                }

                using (response)
                {
                    if (current.RequestUri is not { } from)
                    {
                        return Refusal(HttpStatusCode.BadRequest, "The endpoint redirect has no address to resolve against.", hop + 1, null);
                    }

                    var next = location.IsAbsoluteUri ? location : new Uri(from, location);
                    if (next.Scheme != Uri.UriSchemeHttp && next.Scheme != Uri.UriSchemeHttps)
                    {
                        return Refusal(HttpStatusCode.BadRequest, "The endpoint redirected to a non-HTTP address, which is refused.", hop + 1, from);
                    }

                    if (IsSameOrigin(from, next) || IsHttpsUpgrade(from, next))
                    {
                        // Still the endpoint the operator typed: replay it, with the credential and the body intact.
                        owned?.Dispose();
                        current = owned = Clone(next, request, body, bodyHeaders);
                        continue;
                    }

                    if (WebSearchPluginProvider.IsPrivateOrLoopbackHost(next))
                    {
                        return Refusal(HttpStatusCode.Forbidden, SafeWebFetch.BlockedMessage, hop + 1, from);
                    }

                    return Refusal(HttpStatusCode.Forbidden,
                        "The endpoint redirected to a different origin, which is refused because the configured credentials would travel with it.", hop + 1, from);
                }
            }

            return Refusal(HttpStatusCode.GatewayTimeout, "The endpoint redirected too many times.", SafeWebFetch.MaxRedirects + 1, current.RequestUri);
        }
        finally
        {
            owned?.Dispose();
        }
    }

    /// <summary>
    /// Replays a hop on the same origin with the same method and body: a chat completion is a POST, and answering a
    /// redirect with a GET would drop the prompt the way the framework's own replay does (measured: POST then GET).
    /// Headers come from the original request, since the client's defaults are already merged into it.
    /// </summary>
    private static HttpRequestMessage Clone(
        Uri next,
        HttpRequestMessage original,
        byte[]? body,
        HttpContentHeaders? bodyHeaders)
    {
        var clone = new HttpRequestMessage(original.Method, next);
        foreach (var header in original.Headers)
        {
            clone.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        clone.Version = original.Version;
        clone.VersionPolicy = original.VersionPolicy;

        if (body is not null)
        {
            clone.Content = new ByteArrayContent(body);
            CopyContentHeaders(bodyHeaders, clone.Content.Headers);
        }

        return clone;
    }

    /// <summary>Copies the media type of the buffered body; ByteArrayContent computes its own Content-Length.</summary>
    private static void CopyContentHeaders(HttpContentHeaders? from, HttpContentHeaders to)
    {
        if (from?.ContentType is { } contentType)
        {
            to.ContentType = contentType;
        }
    }

    /// <summary>
    /// True when the hop addresses the very endpoint that was configured (same scheme, host and port). Redirects of
    /// that kind are what a gateway in front of a provider normally issues, and the vetting question (#261) is about
    /// hops the operator never typed - which a port change is: 127.0.0.1:11434 and 127.0.0.1:8080 are different
    /// services, so port has to be part of the comparison and not just the host.
    /// </summary>
    private static bool IsSameOrigin(Uri from, Uri next) =>
        string.Equals(from.Scheme, next.Scheme, StringComparison.OrdinalIgnoreCase)
        && string.Equals(from.Host, next.Host, StringComparison.OrdinalIgnoreCase)
        && from.Port == next.Port;

    /// <summary>Plain HTTP to HTTPS on the same host: the legitimate upgrade a provider issues from its root URL.</summary>
    private static bool IsHttpsUpgrade(Uri from, Uri next) =>
        from.Scheme == Uri.UriSchemeHttp && next.Scheme == Uri.UriSchemeHttps
        && string.Equals(from.Host, next.Host, StringComparison.OrdinalIgnoreCase);

    private static bool IsRedirect(HttpStatusCode code) =>

        code is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect;

    /// <summary>
    /// Builds the refusal the SDK turns into an opaque error, and traces it first (#265). Two things stay out of the
    /// log line: the address of the refused hop, which is an internal host the operator never configured and the log
    /// file is size-capped but not access-controlled (#239), and any credential the configured URL might carry in its
    /// userinfo - which is why the origin is rebuilt from scheme, host and port rather than printed as a URI. What the
    /// line does name is that origin: with more than one endpoint configured, "a redirect was refused" cannot be
    /// diagnosed without knowing which endpoint was refused (#267).
    /// </summary>
    private HttpResponseMessage Refusal(HttpStatusCode statusCode, string reason, int hop, Uri? origin)
    {
        _logger.LogWarning("Refused a redirect from {EndpointOrigin} at hop {HopIndex}: {Reason}",
            origin is null ? "(no address)" : $"{origin.Scheme}://{origin.Host}:{origin.Port}", hop, reason);
        return new HttpResponseMessage(statusCode)
        {
            ReasonPhrase = reason,
            Content = new StringContent(reason, System.Text.Encoding.UTF8, "text/plain")
        };
    }
}
