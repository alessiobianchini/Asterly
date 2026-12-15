using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Asterly.Api.Plugins;

/// <summary>
/// SSRF-hardened page fetch for the web_fetch tool (#108): redirects are followed manually and every hop is
/// re-validated, the connection is pinned to a vetted IP (closes DNS rebinding), and the body is read with a size cap.
/// </summary>
internal static class SafeWebFetch
{
    public const int MaxRedirects = 5;
    public const int MaxBodyBytes = 2 * 1024 * 1024;
    public const string BlockedMessage = "Fetching private or loopback addresses is blocked for security.";

    public static HttpClient CreateClient()
    {
        var client = new HttpClient(CreateHandler(), disposeHandler: true) { Timeout = TimeSpan.FromSeconds(30) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Asterly/1.0");
        return client;
    }

    /// <summary>
    /// The handler behind <see cref="CreateClient"/>: manual redirects plus a connect-time re-check of the address.
    /// Exposed so the settings that make that re-check authoritative can be asserted directly (#595).
    /// </summary>
    public static SocketsHttpHandler CreateHandler()
    {
        return new SocketsHttpHandler
        {
            // #595: with a system proxy in play the handler hands ConnectCallback the proxy's endpoint, so the
            // guard below vetts a host the operator configured instead of the host the model named, and the
            // address check passes on the proxy while the payload leaves for anywhere. web_fetch is a public
            // page reader, so it never delegates vetting to a proxy.
            UseProxy = false,
            AllowAutoRedirect = false,
            ConnectCallback = async (context, ct) =>
                await ConnectToSafeHostAsync(context.DnsEndPoint, null, ct).ConfigureAwait(false)
        };
    }

    /// <summary>Resolves the host once, refuses any private/reserved answer and connects to the vetted address.</summary>
    public static async ValueTask<Stream> ConnectToSafeHostAsync(
        DnsEndPoint endpoint,
        Func<string, CancellationToken, Task<IPAddress[]>>? resolve,
        CancellationToken ct)
    {
        var addresses = await (resolve is null
            ? Dns.GetHostAddressesAsync(endpoint.Host, ct)
            : resolve(endpoint.Host, ct)).ConfigureAwait(false);

        if (addresses.Length == 0 || addresses.Any(WebSearchPluginProvider.IsPrivateOrReservedAddress))
        {
            throw new HttpRequestException(BlockedMessage);
        }

        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(addresses, endpoint.Port, ct).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>Fetches the page body as text; on failure Ok is false and Text is a short user-facing reason.</summary>
    public static async Task<(bool Ok, string Text)> FetchAsync(HttpClient client, Uri uri, CancellationToken ct)
    {
        var current = uri;
        for (var hop = 0; hop <= MaxRedirects; hop++)
        {
            if (WebSearchPluginProvider.IsPrivateOrLoopbackHost(current))
            {
                return (false, BlockedMessage);
            }

            using var response = await client.GetAsync(current, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (IsRedirect(response.StatusCode) && response.Headers.Location is { } location)
            {
                current = location.IsAbsoluteUri ? location : new Uri(current, location);
                if (current.Scheme != Uri.UriSchemeHttp && current.Scheme != Uri.UriSchemeHttps)
                {
                    return (false, "URL must be a valid http or https address.");
                }

                continue;
            }

            if (!response.IsSuccessStatusCode)
            {
                return (false, $"HTTP {(int)response.StatusCode} fetching {uri}.");
            }

            return (true, await ReadCappedAsync(response, ct).ConfigureAwait(false));
        }

        return (false, $"Too many redirects fetching {uri}.");
    }

    private static bool IsRedirect(HttpStatusCode code) =>
        code is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect;

    private static async Task<string> ReadCappedAsync(HttpResponseMessage response, CancellationToken ct)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var buffer = new byte[16 * 1024];
        using var collected = new MemoryStream();
        int read;
        while (collected.Length < MaxBodyBytes &&
               (read = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, MaxBodyBytes - collected.Length)), ct).ConfigureAwait(false)) > 0)
        {
            collected.Write(buffer, 0, read);
        }

        return Encoding.UTF8.GetString(collected.GetBuffer(), 0, (int)collected.Length);
    }
}
