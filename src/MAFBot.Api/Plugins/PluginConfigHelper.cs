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
