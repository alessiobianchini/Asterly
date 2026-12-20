using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Asterly.Api.Data;
using Microsoft.Extensions.AI;

namespace Asterly.Api.Plugins;

/// <summary>
/// Built-in web search and safe HTTP page fetch plugin (supports DuckDuckGo, Tavily, or SearXNG).
/// </summary>
public sealed partial class WebSearchPluginProvider(IHttpClientFactory httpClientFactory) : IBotPluginProvider
{
    public const string PluginKind = "builtin:web-search";
    private const int MaxFetchChars = 12_000;

    [GeneratedRegex("<[^>]+>")]
    private static partial Regex HtmlTagRegex();

    public string Kind => PluginKind;

    public IReadOnlyList<AITool> CreateTools(PluginRegistryEntry entry, ApprovalPolicy approvalPolicy)
    {
        var config = PluginConfigHelper.ReadStringMap(entry.ConfigJson);
        var provider = config.GetValueOrDefault("provider", "duckduckgo").Trim().ToLowerInvariant();
        var apiKey = config.GetValueOrDefault("apiKey", string.Empty);
        var baseUrl = (string.IsNullOrWhiteSpace(entry.EndpointOrCommand) ? "https://api.duckduckgo.com" : entry.EndpointOrCommand.Trim()).TrimEnd('/');

        var webSearch = AIFunctionFactory.Create(
            async (string query, CancellationToken ct) =>
            {
                if (string.IsNullOrWhiteSpace(query))
                {
                    return "Search query is required.";
                }

                using var client = SafeEndpointClient.Create(httpClientFactory);
                client.DefaultRequestHeaders.UserAgent.ParseAdd("Asterly/1.0");

                if (provider == "tavily" && !string.IsNullOrWhiteSpace(apiKey))
                {
                    using var content = new StringContent(
                        JsonSerializer.Serialize(new { api_key = apiKey, query, max_results = 5 }),
                        Encoding.UTF8,
                        "application/json");
                    using var resp = await SafeEndpointClient.PostAsync(client, $"{baseUrl}/search", content, ct);
                    return await resp.Content.ReadAsStringAsync(ct);
                }

                if (provider == "searxng")
                {
                    using var resp = await SafeEndpointClient.GetAsync(
                        client,
                        $"{baseUrl}/search?q={Uri.EscapeDataString(query)}&format=json",
                        ct);
                    return await resp.Content.ReadAsStringAsync(ct);
                }

                using var ddgResp = await SafeEndpointClient.GetAsync(
                    client,
                    $"{baseUrl}/?q={Uri.EscapeDataString(query)}&format=json&no_html=1&skip_disambig=1",
                    ct);
                return await ddgResp.Content.ReadAsStringAsync(ct);
            },
            name: "web_search",
            description: "Searches the web for documentation, facts, and recent information.");

        var webFetch = AIFunctionFactory.Create(
            async (string url, CancellationToken ct) =>
            {
                if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                    (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                {
                    return "URL must be a valid http or https address.";
                }

                using var client = SafeWebFetch.CreateClient();
                (bool Ok, string Text) fetched;
                try
                {
                    fetched = await SafeWebFetch.FetchAsync(client, uri, ct);
                }
                catch (HttpRequestException ex) when (ex.Message == SafeWebFetch.BlockedMessage ||
                                                       ex.InnerException?.Message == SafeWebFetch.BlockedMessage)
                {
                    return SafeWebFetch.BlockedMessage;
                }

                if (!fetched.Ok)
                {
                    return fetched.Text;
                }

                var raw = fetched.Text;

                var stripped = HtmlTagRegex().Replace(raw, " ");
                var normalized = Regex.Replace(stripped, @"\s+", " ").Trim();
                return normalized.Length > MaxFetchChars
                    ? normalized[..MaxFetchChars] + "...[truncated]"
                    : normalized;
            },
            name: "web_fetch",
            description: "Fetches and extracts readable text from a public web URL.");

        return [webSearch, webFetch];
    }

    public async Task<PluginTestResult> TestConnectionAsync(PluginRegistryEntry entry, CancellationToken ct)
    {
        var baseUrl = (string.IsNullOrWhiteSpace(entry.EndpointOrCommand) ? "https://api.duckduckgo.com" : entry.EndpointOrCommand.Trim()).TrimEnd('/');
        try
        {
            using var client = SafeEndpointClient.Create(httpClientFactory);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Asterly/1.0");
            using var resp = await SafeEndpointClient.GetAsync(client, $"{baseUrl}/?q=test&format=json", ct);
            return resp.IsSuccessStatusCode
                ? new PluginTestResult(true, $"WebSearch endpoint reachable ({(int)resp.StatusCode}).")
                : new PluginTestResult(false, $"WebSearch endpoint returned HTTP {(int)resp.StatusCode}.");
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            // The transport message carries the resolved host, port and path of the hop that failed; the
            // settings UI renders this string, so it reports only the reason that is safe to show (#256).
            return new PluginTestResult(false, ex is HttpRequestException
                ? "WebSearch endpoint could not be reached."
                : "WebSearch request timed out.");
        }
    }

    public static bool IsPrivateOrLoopbackHost(Uri uri)
    {
        if (uri.IsLoopback ||
            string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase) ||
            uri.Host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) ||
            uri.Host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (IPAddress.TryParse(uri.Host, out var ip))
        {
            return IsPrivateOrReservedAddress(ip);
        }

        try
        {
            var addresses = Dns.GetHostAddresses(uri.DnsSafeHost);
            if (addresses.Length == 0)
            {
                return true;
            }

            return addresses.Any(IsPrivateOrReservedAddress);
        }
        catch
        {
            return true;
        }
    }

    internal static bool IsPrivateOrReservedAddress(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6)
        {
            ip = ip.MapToIPv4();
        }

        // NAT64 (64:ff9b::/96) embeds an IPv4 address in the last 4 bytes: vet the embedded address.
        if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
        {
            var v6 = ip.GetAddressBytes();
            if (v6[0] == 0x00 && v6[1] == 0x64 && v6[2] == 0xff && v6[3] == 0x9b && v6[4..12].All(b => b == 0))
            {
                return IsPrivateOrReservedAddress(new IPAddress(v6[12..16]));
            }
        }

        if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any))
        {
            return true;
        }

        if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            var bytes = ip.GetAddressBytes();
            return bytes[0] == 0 ||
                   bytes[0] == 10 ||
                   bytes[0] == 127 ||
                   (bytes[0] == 100 && bytes[1] >= 64 && bytes[1] <= 127) ||
                   (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31) ||
                   (bytes[0] == 192 && bytes[1] == 168) ||
                   (bytes[0] == 169 && bytes[1] == 254) ||
                   IsNonRoutableIpv4(bytes) ||
                   bytes[0] >= 224; // multicast, reserved and broadcast
        }

        if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
        {
            if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6Multicast)
            {
                return true;
            }

            var bytes = ip.GetAddressBytes();
            // fc00::/7 Unique Local Addresses
            if ((bytes[0] & 0xfe) == 0xfc)
            {
                return true;
            }

            // #625: fail closed on everything that is not plain global unicast. The special-purpose blocks above
            // are already refused; the ones below LOOK like global unicast, which is why they need naming: 6to4
            // carries an IPv4 address inside itself, so 2002:7f00:1:: is 127.0.0.1 wearing a public prefix, and a
            // Teredo or 6to4 stack on the host turns that into a route to the internal network. Reachability
            // depends on adapters this app cannot see, so vetting must not depend on them either.
            if ((bytes[0] & 0xe0) != 0x20)
            {
                return true; // outside 2000::/3
            }

            if (bytes[0] == 0x20 && bytes[1] == 0x02)
            {
                return true; // 2002::/16 6to4
            }

            // 2001::/23 covers the whole low end of the 2001 allocation: Teredo 2001:0000::/32, ORCHIDv2
            // 2001:0010::/28 and the 6to4 site prefix 2001:0020::/28. Refusing the block instead of the three
            // mechanisms inside it means the next IETF assignment under 2001::/23 fails closed on its own (#627).
            if (bytes[0] == 0x20 && bytes[1] == 0x01 && (bytes[2] & 0xfe) == 0x00)
            {
                return true; // 2001::/23 Teredo, ORCHIDv2, 6to4 site prefix
            }

            if (bytes[0] == 0x20 && bytes[1] == 0x01 && bytes[2] == 0x0d && bytes[3] == 0xb8)
            {
                return true; // 2001:db8::/32 documentation
            }
        }

        return false;
    }

    /// <summary>IPv4 blocks that are reserved by IETF for documentation, testing, benchmarking or protocol
    /// assignments: never routable, so refusing them saves the fetch timeout instead of spending it (#625).</summary>
    private static bool IsNonRoutableIpv4(byte[] bytes) =>
        (bytes[0] == 192 && bytes[1] == 0 && bytes[2] == 0) ||                        // 192.0.0.0/24
        (bytes[0] == 192 && bytes[1] == 0 && bytes[2] == 2) ||                        // TEST-NET-1
        (bytes[0] == 192 && bytes[1] == 88 && bytes[2] == 99) ||                      // deprecated 6to4 relay
        (bytes[0] == 198 && (bytes[1] == 18 || bytes[1] == 19)) ||                    // benchmarking 198.18.0.0/15
        (bytes[0] == 198 && bytes[1] == 51 && bytes[2] == 100) ||                     // TEST-NET-2
        (bytes[0] == 203 && bytes[1] == 0 && bytes[2] == 113);                        // TEST-NET-3
}
