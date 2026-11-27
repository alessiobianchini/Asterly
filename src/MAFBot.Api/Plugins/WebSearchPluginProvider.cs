using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MAFBot.Api.Data;
using Microsoft.Extensions.AI;

namespace MAFBot.Api.Plugins;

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

    public IReadOnlyList<AITool> CreateTools(PluginRegistryEntry entry, BotDefinition bot)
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

                using var client = httpClientFactory.CreateClient();
                client.DefaultRequestHeaders.UserAgent.ParseAdd("MAFBot/1.0");

                if (provider == "tavily" && !string.IsNullOrWhiteSpace(apiKey))
                {
                    using var content = new StringContent(
                        JsonSerializer.Serialize(new { api_key = apiKey, query, max_results = 5 }),
                        Encoding.UTF8,
                        "application/json");
                    using var resp = await client.PostAsync($"{baseUrl}/search", content, ct);
                    return await resp.Content.ReadAsStringAsync(ct);
                }

                if (provider == "searxng")
                {
                    using var resp = await client.GetAsync(
                        $"{baseUrl}/search?q={Uri.EscapeDataString(query)}&format=json",
                        ct);
                    return await resp.Content.ReadAsStringAsync(ct);
                }

                using var ddgResp = await client.GetAsync(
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

                if (IsPrivateOrLoopbackHost(uri))
                {
                    return "Fetching private or loopback addresses is blocked for security.";
                }

                using var client = httpClientFactory.CreateClient();
                client.DefaultRequestHeaders.UserAgent.ParseAdd("MAFBot/1.0");
                using var resp = await client.GetAsync(uri, ct);
                var raw = await resp.Content.ReadAsStringAsync(ct);
                if (!resp.IsSuccessStatusCode)
                {
                    return $"HTTP {(int)resp.StatusCode} fetching {url}.";
                }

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
            using var client = httpClientFactory.CreateClient();
            client.DefaultRequestHeaders.UserAgent.ParseAdd("MAFBot/1.0");
            using var resp = await client.GetAsync($"{baseUrl}/?q=test&format=json", ct);
            return resp.IsSuccessStatusCode
                ? new PluginTestResult(true, $"WebSearch endpoint reachable ({(int)resp.StatusCode}).")
                : new PluginTestResult(false, $"WebSearch endpoint returned HTTP {(int)resp.StatusCode}.");
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            return new PluginTestResult(false, $"WebSearch unreachable: {ex.Message}");
        }
    }

    public static bool IsPrivateOrLoopbackHost(Uri uri)
    {
        if (uri.IsLoopback || string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (IPAddress.TryParse(uri.Host, out var ip))
        {
            var bytes = ip.GetAddressBytes();
            if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
            {
                return bytes[0] == 10 ||
                       bytes[0] == 127 ||
                       (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31) ||
                       (bytes[0] == 192 && bytes[1] == 168) ||
                       (bytes[0] == 169 && bytes[1] == 254);
            }
        }

        return false;
    }
}
