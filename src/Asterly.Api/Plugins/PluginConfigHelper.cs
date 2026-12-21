using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Asterly.Api.Plugins;

/// <summary>
/// Helpers for parsing, redacting, and merging secret-bearing plugin JSON configuration.
/// </summary>
public static partial class PluginConfigHelper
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
    /// Plugin kinds whose <c>EndpointOrCommand</c> is a webhook URL that is itself the credential (#283): it is masked
    /// down to scheme and host wherever it leaves the API. See <see cref="IsEncryptedEndpointKind"/> for encryption.
    /// </summary>
    internal static bool IsSecretEndpointKind(string? kind) =>
        string.Equals(kind?.Trim(), "builtin:notifier", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Kinds whose <c>EndpointOrCommand</c> is encrypted at rest: a notifier webhook URL (#283) and the connection
    /// string of a read-only SQL plugin (#383). Everything else keeps a plain column.
    /// </summary>
    internal static bool IsEncryptedEndpointKind(string? kind) => IsSecretEndpointKind(kind) || IsConnectionStringEndpointKind(kind);

    /// <summary>
    /// True when a plugin that needs a secret has none stored: an empty notifier webhook, or a connection string whose
    /// password keyword has no value. That is what a replace-import of a no-secrets bundle leaves behind (issue 393).
    /// A connection string with no password keyword (a file path, integrated security) is complete as it is.
    /// </summary>
    internal static bool IsSecretMissing(string? kind, string? storedEndpoint)
    {
        if (IsSecretEndpointKind(kind))
        {
            return string.IsNullOrWhiteSpace(storedEndpoint);
        }

        if (IsConnectionStringEndpointKind(kind))
        {
            return ConnectionStringCredentialRegex().Matches(storedEndpoint ?? string.Empty)
                .Any(match => string.IsNullOrWhiteSpace(match.Groups[3].Value));
        }

        return false;
    }

    /// <summary>The kind whose <c>EndpointOrCommand</c> is a connection string rather than a URL.</summary>
    private static bool IsConnectionStringEndpointKind(string? kind) =>
        string.Equals(kind?.Trim(), "builtin:sql-readonly", StringComparison.OrdinalIgnoreCase);

    /// <summary>Credential keywords of a connection string; values containing <c>;</c> cannot be represented in one.</summary>
    [GeneratedRegex(@"(^|;\s*)(password|pwd)\s*=\s*([^;]*)", RegexOptions.IgnoreCase)]
    private static partial Regex ConnectionStringCredentialRegex();

    /// <summary>
    /// Masks the credential of a connection string down to <c>***</c>, leaving the rest (host, file name) readable so
    /// two databases can still be told apart. A value with no credential keyword is a plain path and passes through.
    /// </summary>
    private static string MaskConnectionString(string value) =>
        ConnectionStringCredentialRegex().Replace(value, "$1$2=" + RedactedPlaceholder);

    /// <summary>
    /// Replaces a masked credential in <paramref name="incoming"/> with the stored one, so editing a connection string
    /// through the round trip changes everything except the password that the UI never received.
    /// </summary>
    private static string MergeConnectionString(string? existing, string incoming)
    {
        var stored = ConnectionStringCredentialRegex().Matches(existing ?? string.Empty);
        if (stored.Count == 0)
        {
            // Nothing stored to take the credential from: the placeholder must not become the password (#393).
            return ConnectionStringCredentialRegex().Replace(incoming, match =>
                string.Equals(match.Groups[3].Value, RedactedPlaceholder, StringComparison.Ordinal)
                    ? $"{match.Groups[1].Value}{match.Groups[2].Value}="
                    : match.Value);
        }

        var next = 0;
        return ConnectionStringCredentialRegex().Replace(incoming, match =>
        {
            if (!string.Equals(match.Groups[3].Value, RedactedPlaceholder, StringComparison.Ordinal) || next >= stored.Count)
            {
                return match.Value;
            }

            return $"{match.Groups[1].Value}{match.Groups[2].Value}={stored[next++].Groups[3].Value}";
        });
    }

    /// <summary>
    /// Masks what the endpoint of a plugin reveals: the webhook URL down to scheme and host plus <c>/***</c>, a
    /// connection string down to its credential keyword only (#379). Both keep enough to tell two entries apart.
    /// Other kinds, whose endpoint is a public base URL or a command, pass through.
    /// </summary>
    public static string MaskEndpoint(string? kind, string? endpoint)
    {
        var value = endpoint ?? string.Empty;
        if (string.IsNullOrWhiteSpace(value))
        {
            return value;
        }

        if (IsConnectionStringEndpointKind(kind))
        {
            return MaskConnectionString(value);
        }

        if (!IsSecretEndpointKind(kind))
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
        if (IsConnectionStringEndpointKind(kind))
        {
            return MergeConnectionString(existing, value);
        }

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
                    !Asterly.Api.Data.SecretProtector.IsUnreadable(prop.Value.GetString()))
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

    /// <summary>
    /// 866: ReadStringMap keeps only JSON string values, so a boolean setting written the way the docs phrase it
    /// (skipPermissions: true, unquoted) was invisible to every provider: the flag stayed off with no log line, and
    /// after 853 even the "the floor suppressed it" warning could not fire. This reads one boolean key straight from
    /// the document and accepts both the quoted and the unquoted spelling.
    /// </summary>
    public static bool ReadBool(string? configJson, string key, bool defaultValue = false)
    {
        if (string.IsNullOrWhiteSpace(configJson))
        {
            return defaultValue;
        }

        try
        {
            using var doc = JsonDocument.Parse(configJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return defaultValue;
            }

            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (!string.Equals(prop.Name, key, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (prop.Value.ValueKind == JsonValueKind.String)
                {
                    // bool.TryParse is case-insensitive and rejects "yes"/"1", so a value that is not a bool
                    // spelling stays off instead of being guessed at.
                    return bool.TryParse(prop.Value.GetString(), out var parsed) ? parsed : defaultValue;
                }

                return prop.Value.ValueKind == JsonValueKind.True;
            }
        }
        catch (JsonException)
        {
            // Ignore malformed JSON here; endpoints validate syntax on write.
        }

        return defaultValue;
    }

    /// <summary>
    /// 872: the numeric twin of <see cref="ReadBool"/>. ReadStringMap keeps only JSON string values, so a setting
    /// written the way an admin writes a number (timeoutSeconds: 300, unquoted) was invisible and the provider
    /// silently used its default - the call then timed out earlier than configured, with nothing in the logs or the
    /// plugin UI contradicting it. Quoted and unquoted spellings behave identically; anything else, or anything not
    /// positive, keeps the caller's default, and a parsed value is clamped to <paramref name="max"/>.
    /// </summary>
    public static int ReadInt(string? configJson, string key, int defaultValue, int max)
    {
        if (string.IsNullOrWhiteSpace(configJson))
        {
            return defaultValue;
        }

        try
        {
            using var doc = JsonDocument.Parse(configJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return defaultValue;
            }

            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (!string.Equals(prop.Name, key, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                // Same rule as the old int.TryParse on the string map: only a plain integer spelling counts, so
                // "1e9", null, true or "yes" fall back instead of being guessed at.
                var parsed = prop.Value.ValueKind switch
                {
                    JsonValueKind.Number => prop.Value.TryGetInt32(out var n) ? n : defaultValue,
                    JsonValueKind.String => int.TryParse(prop.Value.GetString(), out var s) ? s : defaultValue,
                    _ => defaultValue,
                };

                return parsed > 0 ? Math.Min(parsed, max) : defaultValue;
            }
        }
        catch (JsonException)
        {
            // Ignore malformed JSON here; endpoints validate syntax on write.
        }

        return defaultValue;
    }
}
