using System.Text.Json;
using System.Text.Json.Nodes;

namespace MAFBot.Api.Plugins;

/// <summary>
/// Helpers for parsing, redacting, and merging secret-bearing plugin JSON configuration.
/// </summary>
public static class PluginConfigHelper
{
    public const string RedactedPlaceholder = "***";

    internal static bool IsSecretKey(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return false;
        }

        return key.Contains("token", StringComparison.OrdinalIgnoreCase) ||
               key.Contains("secret", StringComparison.OrdinalIgnoreCase) ||
               key.Contains("password", StringComparison.OrdinalIgnoreCase) ||
               key.Contains("apikey", StringComparison.OrdinalIgnoreCase) ||
               key.Contains("api_key", StringComparison.OrdinalIgnoreCase) ||
               key.Contains("credential", StringComparison.OrdinalIgnoreCase) ||
               key.Contains("connectionstring", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(key, "pat", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(key, "authorization", StringComparison.OrdinalIgnoreCase);
    }

    private static readonly string[] HttpPluginKinds =
        ["builtin:github", "builtin:azure-devops", "builtin:jira", "builtin:notifier", "builtin:web-search"];

    /// <summary>Plugin kinds whose endpoint is an http(s) base URL; matched case-insensitively like provider dispatch (#287).</summary>
    public static bool IsHttpPluginKind(string? kind) =>
        HttpPluginKinds.Contains(kind?.Trim() ?? string.Empty, StringComparer.OrdinalIgnoreCase);

    /// <summary>Built-in kinds are stored lower-case so every comparison agrees; other kinds (MCP, ...) are only trimmed.</summary>
    public static string NormalizeKind(string? kind)
    {
        var value = kind?.Trim() ?? string.Empty;
        return value.StartsWith("builtin:", StringComparison.OrdinalIgnoreCase) ? value.ToLowerInvariant() : value;
    }

    /// <summary>True when <paramref name="endpoint"/> is acceptable for <paramref name="kind"/>: blank, or http(s) for an HTTP kind.</summary>
    public static bool IsValidEndpointForKind(string? kind, string? endpoint)
    {
        if (!IsHttpPluginKind(kind) || string.IsNullOrWhiteSpace(endpoint))
        {
            return true;
        }

        return Uri.TryCreate(endpoint.Trim(), UriKind.Absolute, out var uri) &&
               (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
    }

    /// <summary>
    /// Plugin kinds whose <c>EndpointOrCommand</c> is itself a credential: a chat webhook URL lets whoever holds it
    /// post into the channel (#283). Their endpoint is masked wherever it leaves the API.
    /// </summary>
    internal static bool IsSecretEndpointKind(string? kind) =>
        string.Equals(kind?.Trim(), "builtin:notifier", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Masks the endpoint of a secret-endpoint plugin down to scheme and host plus <c>/***</c>, which is enough to tell
    /// webhooks apart without being able to use them. Other kinds, whose endpoint is a public base URL, pass through.
    /// </summary>
    public static string MaskEndpoint(string? kind, string? endpoint)
    {
        var value = endpoint ?? string.Empty;
        if (!IsSecretEndpointKind(kind) || string.IsNullOrWhiteSpace(value))
        {
            return value;
        }

        return Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri)
            ? $"{uri.Scheme}://{uri.Host}/{RedactedPlaceholder}"
            : RedactedPlaceholder;
    }

    /// <summary>
    /// The endpoint to store when a request carries <paramref name="incoming"/>. A masked value sent back (the editor
    /// round trip, or an export made without secrets) means "keep what is stored", as <c>***</c> does for config
    /// secrets; anything else replaces the stored value.
    /// </summary>
    public static string MergeEndpoint(string? kind, string? existing, string? incoming)
    {
        var value = incoming?.Trim() ?? string.Empty;
        if (IsSecretEndpointKind(kind) &&
            (value == RedactedPlaceholder || value.EndsWith("/" + RedactedPlaceholder, StringComparison.Ordinal)))
        {
            return existing ?? string.Empty;
        }

        return value;
    }

    public static string RedactConfigJson(string? configJson)
    {
        if (string.IsNullOrWhiteSpace(configJson))
        {
            return "{}";
        }

        try
        {
            var node = JsonNode.Parse(configJson);
            if (node is null)
            {
                return "{}";
            }

            RedactNode(node);
            return node.ToJsonString();
        }
        catch (JsonException)
        {
            return "{}";
        }
    }

    private static void RedactNode(JsonNode node)
    {
        if (node is JsonObject obj)
        {
            foreach (var key in obj.Select(kv => kv.Key).ToList())
            {
                var child = obj[key];
                if (child is null)
                {
                    continue;
                }

                if (IsSecretKey(key) &&
                    child is JsonValue val &&
                    val.TryGetValue<string>(out var str) &&
                    !string.IsNullOrWhiteSpace(str))
                {
                    obj[key] = RedactedPlaceholder;
                }
                else
                {
                    RedactNode(child);
                }
            }
        }
        else if (node is JsonArray arr)
        {
            foreach (var item in arr)
            {
                if (item is not null)
                {
                    RedactNode(item);
                }
            }
        }
    }

    public static string MergeConfigJson(string? existingConfigJson, string? incomingConfigJson)
    {
        if (string.IsNullOrWhiteSpace(incomingConfigJson))
        {
            return string.IsNullOrWhiteSpace(existingConfigJson) ? "{}" : existingConfigJson;
        }

        try
        {
            var incomingNode = JsonNode.Parse(incomingConfigJson);
            if (incomingNode is not JsonObject incomingObj)
            {
                return incomingConfigJson;
            }

            JsonObject? existingObj = null;
            if (!string.IsNullOrWhiteSpace(existingConfigJson))
            {
                existingObj = JsonNode.Parse(existingConfigJson) as JsonObject;
            }

            if (existingObj is not null)
            {
                MergeRedactedSecrets(incomingObj, existingObj);
            }

            return incomingObj.ToJsonString();
        }
        catch (JsonException)
        {
            return incomingConfigJson;
        }
    }

    private static void MergeRedactedSecrets(JsonNode incomingNode, JsonNode existingNode)
    {
        if (incomingNode is JsonObject incomingObj && existingNode is JsonObject existingObj)
        {
            foreach (var key in incomingObj.Select(kv => kv.Key).ToList())
            {
                var val = incomingObj[key];
                if (val is null || !existingObj.TryGetPropertyValue(key, out var existingVal) || existingVal is null)
                {
                    continue;
                }

                if (IsSecretKey(key) &&
                    val is JsonValue jv &&
                    jv.TryGetValue<string>(out var str) &&
                    str == RedactedPlaceholder)
                {
                    incomingObj[key] = existingVal.DeepClone();
                }
                else
                {
                    MergeRedactedSecrets(val, existingVal);
                }
            }
        }
        else if (incomingNode is JsonArray incomingArr && existingNode is JsonArray existingArr)
        {
            var count = Math.Min(incomingArr.Count, existingArr.Count);
            for (var i = 0; i < count; i++)
            {
                if (incomingArr[i] is { } inItem && existingArr[i] is { } exItem)
                {
                    MergeRedactedSecrets(inItem, exItem);
                }
            }
        }
    }

    public static Dictionary<string, string> ReadStringMap(string? configJson)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(configJson))
        {
            return result;
        }

        try
        {
            using var doc = JsonDocument.Parse(configJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return result;
            }

            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.String &&
                    !MAFBot.Api.Data.SecretProtector.IsUnreadable(prop.Value.GetString()))
                {
                    result[prop.Name] = prop.Value.GetString() ?? string.Empty;
                }
            }
        }
        catch (JsonException)
        {
            // Ignore malformed JSON here; endpoints validate syntax on write.
        }

        return result;
    }
}
