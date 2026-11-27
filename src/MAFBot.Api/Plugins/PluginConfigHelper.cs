using System.Text.Json;
using System.Text.Json.Nodes;

namespace MAFBot.Api.Plugins;

/// <summary>
/// Helpers for parsing, redacting, and merging secret-bearing plugin JSON configuration.
/// </summary>
public static class PluginConfigHelper
{
    public const string RedactedPlaceholder = "***";

    private static readonly HashSet<string> SecretKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "token",
        "pat",
        "apiKey",
        "secret",
        "password"
    };

    public static string RedactConfigJson(string? configJson)
    {
        if (string.IsNullOrWhiteSpace(configJson))
        {
            return "{}";
        }

        try
        {
            var node = JsonNode.Parse(configJson);
            if (node is not JsonObject obj)
            {
                return configJson;
            }

            foreach (var key in obj.Select(kv => kv.Key).ToList())
            {
                if (SecretKeys.Contains(key) && obj[key] is JsonValue val &&
                    val.TryGetValue<string>(out var str) && !string.IsNullOrWhiteSpace(str))
                {
                    obj[key] = RedactedPlaceholder;
                }
            }

            return obj.ToJsonString();
        }
        catch (JsonException)
        {
            return "{}";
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
                foreach (var key in SecretKeys)
                {
                    if (incomingObj.TryGetPropertyValue(key, out var val) &&
                        val is JsonValue jv &&
                        jv.TryGetValue<string>(out var str) &&
                        str == RedactedPlaceholder &&
                        existingObj.TryGetPropertyValue(key, out var existingVal) &&
                        existingVal is not null)
                    {
                        incomingObj[key] = existingVal.DeepClone();
                    }
                }
            }

            return incomingObj.ToJsonString();
        }
        catch (JsonException)
        {
            return incomingConfigJson;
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
                if (prop.Value.ValueKind == JsonValueKind.String)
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
