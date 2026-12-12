using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Asterly.Api.Plugins;
using Microsoft.AspNetCore.DataProtection;

namespace Asterly.Api.Data;

/// <summary>
/// Encrypts secrets at rest with ASP.NET Core Data Protection. Stored values carry the <see cref="Prefix"/>;
/// values without it are legacy plaintext. A value that cannot be decrypted (moved database, lost keyring)
/// is kept as ciphertext, never deleted, and is treated as missing by every consumer.
/// </summary>
public sealed class SecretProtector(IDataProtectionProvider provider)
{
    public const string Prefix = "enc:v1:";

    private readonly IDataProtector _protector = provider.CreateProtector("MAFBot.Secrets.v1");

    /// <summary>Encrypts a value for storage; empty and already-encrypted values are returned unchanged.</summary>
    public string? Protect(string? value) =>
        string.IsNullOrEmpty(value) || value.StartsWith(Prefix, StringComparison.Ordinal)
            ? value
            : Prefix + _protector.Protect(value);

    /// <summary>
    /// Decrypts a stored value. Legacy plaintext is returned as is; an undecryptable value is returned unchanged
    /// (still prefixed) so it survives re-saves and <see cref="IsUnreadable"/> reports it.
    /// </summary>
    public string? Unprotect(string? stored)
    {
        if (!IsUnreadable(stored))
        {
            return stored;
        }

        try
        {
            return _protector.Unprotect(stored![Prefix.Length..]);
        }
        catch (CryptographicException)
        {
            return stored;
        }
    }

    /// <summary>True for an in-memory value that is still ciphertext, i.e. could not be decrypted.</summary>
    public static bool IsUnreadable(string? value) => value?.StartsWith(Prefix, StringComparison.Ordinal) == true;

    /// <summary>The value to use at runtime: null when it could not be decrypted.</summary>
    public static string? Readable(string? value) => IsUnreadable(value) ? null : value;

    /// <summary>Encrypts the secret-looking keys of a plugin config; returns the input unchanged when nothing changes.</summary>
    public string ProtectConfigJson(string? configJson) => TransformSecrets(configJson, Protect);

    public string UnprotectConfigJson(string? configJson) => TransformSecrets(configJson, Unprotect);

    /// <summary>True when a (decrypted) plugin config still holds a secret that could not be decrypted.</summary>
    public static bool HasUnreadableSecret(string? configJson)
    {
        var found = false;
        TransformSecrets(configJson, value =>
        {
            found |= IsUnreadable(value);
            return value;
        });
        return found;
    }

    /// <summary>The string values under secret-looking keys of a plugin config.</summary>
    public static IReadOnlyList<string> SecretValues(string? configJson)
    {
        var values = new List<string>();
        TransformSecrets(configJson, value =>
        {
            if (!string.IsNullOrEmpty(value))
            {
                values.Add(value);
            }

            return value;
        });
        return values;
    }

    /// <summary>Removes secrets that could not be decrypted, so they are exported as absent.</summary>
    public static string RemoveUnreadableSecrets(string? configJson)
    {
        if (!HasUnreadableSecret(configJson))
        {
            return string.IsNullOrWhiteSpace(configJson) ? "{}" : configJson;
        }

        var node = JsonNode.Parse(configJson!)!;
        Walk(node, (obj, key, _) => obj.Remove(key), IsUnreadable);
        return node.ToJsonString();
    }

    private static string TransformSecrets(string? configJson, Func<string?, string?> transform)
    {
        if (string.IsNullOrWhiteSpace(configJson))
        {
            return configJson ?? string.Empty;
        }

        JsonNode? node;
        try
        {
            node = JsonNode.Parse(configJson);
        }
        catch (JsonException)
        {
            return configJson;
        }

        if (node is null)
        {
            return configJson;
        }

        var changed = false;
        Walk(node, (obj, key, value) =>
        {
            var transformed = transform(value);
            if (!string.Equals(transformed, value, StringComparison.Ordinal))
            {
                obj[key] = transformed;
                changed = true;
            }
        }, _ => true);

        return changed ? node.ToJsonString() : configJson;
    }

    /// <summary>Visits every non-empty string value under a secret-looking key (same rules as redaction).</summary>
    private static void Walk(JsonNode node, Action<JsonObject, string, string> visit, Func<string, bool> filter)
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

                if (PluginConfigHelper.IsSecretKey(key) &&
                    child is JsonValue value &&
                    value.TryGetValue<string>(out var str) &&
                    !string.IsNullOrEmpty(str))
                {
                    if (filter(str))
                    {
                        visit(obj, key, str);
                    }
                }
                else
                {
                    Walk(child, visit, filter);
                }
            }
        }
        else if (node is JsonArray array)
        {
            foreach (var item in array.ToList())
            {
                if (item is not null)
                {
                    Walk(item, visit, filter);
                }
            }
        }
    }
}
