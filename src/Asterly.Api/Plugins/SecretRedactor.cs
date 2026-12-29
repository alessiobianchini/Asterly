using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Asterly.Api.Data;
using System.Text.RegularExpressions;

namespace Asterly.Api.Plugins;

/// <summary>
/// Value-based secret redaction: masks only the secret part of free text (shell commands, connection
/// strings, URLs, error messages) with "***". Complements the key-based redaction in
/// <see cref="PluginConfigHelper"/>, which cannot see a token embedded in an innocuous argument such as "command".
/// </summary>
public static class SecretRedactor
{
    private const string Mask = PluginConfigHelper.RedactedPlaceholder;
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled;

    // Order matters: the Authorization rule masks "Bearer x" before the bare Bearer rule sees it.
    private static readonly (Regex Pattern, string Replacement)[] Rules =
    [
        // Authorization: [Bearer|Basic|Token] <credential>
        (new Regex(@"(\bAuthorization\s*[:=]\s*(?:(?:Bearer|Basic|Token|Digest)\s+)?)[^\s'"",;]+", Options), "$1" + Mask),
        // Bearer <token>
        (new Regex(@"(\bBearer\s+)[A-Za-z0-9\-._~+/]+=*", Options), "$1" + Mask),
        // GitHub tokens: ghp_/gho_/ghu_/ghs_/ghr_ and fine-grained github_pat_
        (new Regex(@"\b(gh[pousr]_|github_pat_)[A-Za-z0-9_]{16,}", Options), "$1" + Mask),
        // Per-device access tokens (issue 1007): recognizable prefix, 43 base64url characters.
        (new Regex(@"\b(asterly_dt_)[A-Za-z0-9\-_]{16,}", Options), "$1" + Mask),
        // OpenAI/Anthropic-style keys: sk-..., sk-ant-..., sk-proj-...
        (new Regex(@"\b(sk-)[A-Za-z0-9\-_]{16,}", Options), "$1" + Mask),
        // Slack tokens
        (new Regex(@"\b(xox[bpasr]-)[A-Za-z0-9\-]{10,}", Options), "$1" + Mask),
        // JSON Web Tokens: three base64url segments, the first starting with the encoded "{" header.
        (new Regex(@"\b(eyJ)[A-Za-z0-9_\-]{8,}\.[A-Za-z0-9_\-]{8,}\.[A-Za-z0-9_\-]{8,}", Options), "$1" + Mask),
        // PEM private key blocks: keep the markers, drop the body.
        (new Regex(@"(-----BEGIN [A-Z ]*PRIVATE KEY-----)[\s\S]*?(-----END [A-Z ]*PRIVATE KEY-----)", Options), "$1\n" + Mask + "\n$2"),
        // AWS access key ids (long-term AKIA, temporary ASIA).
        (new Regex(@"\b(AKIA|ASIA)[0-9A-Z]{16}\b", RegexOptions.CultureInvariant | RegexOptions.Compiled), "$1" + Mask),
        // Incoming-webhook URLs carry the secret in the path.
        (new Regex(@"(\bhooks\.slack\.com/services/)[A-Za-z0-9/_\-]+", Options), "$1" + Mask),
        (new Regex(@"(\b[a-z0-9\-]+\.webhook\.office\.com/)[^\s'"",]+", Options), "$1" + Mask),
        (new Regex(@"(\bdiscord(?:app)?\.com/api/webhooks/)[^\s'"",]+", Options), "$1" + Mask),
        // Quoted JSON keys: "apiKey": "value"
        (new Regex(
            @"(""(?:(?:access|refresh|auth|id)[_\-]?token|token|password|passwd|pwd|api[_\-]?key|client[_\-]?secret|secret)""\s*:\s*"")[^""]*("")",
            Options), "$1" + Mask + "$2"),
        // Environment-style names (AWS_SECRET_ACCESS_KEY=..., AZURE_OPENAI_KEY=...). Upper case only, so that ordinary
        // identifiers such as primary_key or a prose "token:" are not caught.
        (new Regex(
            @"\b([A-Z][A-Z0-9_]*(?:_KEY|_SECRET|_TOKEN|_PASSWORD|_PWD)\s*[=:]\s*)(?:""[^""]*""|'[^']*'|[^\s;&'"",]+)",
            RegexOptions.CultureInvariant | RegexOptions.Compiled), "$1" + Mask),
        // Credentials in URLs: scheme://user:password@host
        (new Regex(@"(\b[a-z][a-z0-9+.\-]*://[^\s/:@]+:)[^\s/@]+(@)", Options), "$1" + Mask + "$2"),
        // key=value / key: value pairs (query strings, connection strings, CLI flags)
        (new Regex(
            @"(\b(?:(?:access|refresh|auth|id)[_\-]?token|token|password|passwd|pwd|api[_\-]?key|client[_\-]?secret|secret)\s*[=:]\s*)(?:""[^""]*""|'[^']*'|[^\s;&'"",]+)",
            Options), "$1" + Mask),
    ];

    // Shorter values would mask ordinary words; real tokens and keys are longer.
    internal const int MinKnownSecretLength = 8;

    // Exact secret values the app has loaded or saved (endpoint keys, bot keys, plugin secrets), masked
    // wherever they appear even without a recognisable shape. Process-wide; rotated values stay masked.
    private static readonly ConcurrentDictionary<string, byte> KnownSecrets = new(StringComparer.Ordinal);
    private static volatile string[] _knownSecretsLongestFirst = [];

    public static void RegisterKnownSecret(string? value)
    {
        if (value is null || value.Length < MinKnownSecretLength || SecretProtector.IsUnreadable(value) || !KnownSecrets.TryAdd(value, 0))
        {
            return;
        }

        // Longest first, so a secret that contains another one is masked as a whole.
        _knownSecretsLongestFirst = [.. KnownSecrets.Keys.OrderByDescending(k => k.Length)];
    }

    public static string Redact(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text ?? string.Empty;
        }

        foreach (var secret in _knownSecretsLongestFirst)
        {
            text = text.Replace(secret, Mask, StringComparison.Ordinal);
        }

        foreach (var (pattern, replacement) in Rules)
        {
            text = pattern.Replace(text, replacement);
        }

        return text;
    }

    private static readonly JsonSerializerOptions ReadableJson = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly JsonSerializerOptions ReadableIndentedJson = new(ReadableJson) { WriteIndented = true };

    /// <summary>
    /// Serializes tool arguments with both protections: values under secret-looking keys (token, password,
    /// apikey...) become "***", and every other string value goes through <see cref="Redact"/>.
    /// </summary>
    public static string RedactArguments(IDictionary<string, object?>? arguments, bool indented = false)
    {
        if (arguments is null || arguments.Count == 0)
        {
            return "{}";
        }

        var root = JsonSerializer.SerializeToNode(arguments);
        if (root is null)
        {
            return "{}";
        }

        Walk(root, parentKey: null);
        return root.ToJsonString(indented ? ReadableIndentedJson : ReadableJson);
    }

    /// <summary>
    /// Serializes <paramref name="value"/> with every string leaf redacted, so a secret that reaches the output
    /// through free text (an endpoint name, an error message) is masked before the document leaves the machine.
    /// Redacting leaf by leaf instead of over the serialized text keeps the result valid JSON: a rule such as
    /// <c>password: "x"</c> would otherwise consume the quotes and emit <c>"password":***</c>.
    /// </summary>
    public static string RedactJson<TValue>(TValue value, JsonSerializerOptions? options = null)
    {
        var root = JsonSerializer.SerializeToNode(value, options);
        if (root is null)
        {
            return "null";
        }

        Walk(root, parentKey: null);
        // A scalar root is not a container, so Walk would leave it untouched: redact it directly.
        return (Leaf(root, key: null) is { } scalar ? JsonValue.Create(scalar) : root).ToJsonString(options);
    }

    // Mutates in place: only string leaves are replaced, containers keep their parent.
    private static void Walk(JsonNode node, string? parentKey)
    {
        if (node is JsonObject obj)
        {
            foreach (var key in obj.Select(p => p.Key).ToList())
            {
                if (obj[key] is not { } child) continue;
                if (Leaf(child, key) is { } s) obj[key] = s;
                else Walk(child, key);
            }
        }
        else if (node is JsonArray arr)
        {
            for (var i = 0; i < arr.Count; i++)
            {
                if (arr[i] is not { } item) continue;
                if (Leaf(item, parentKey) is { } s) arr[i] = s;
                else Walk(item, parentKey);
            }
        }
    }

    private static string? Leaf(JsonNode node, string? key)
    {
        if (node is not JsonValue value || !value.TryGetValue<string>(out var s))
        {
            return null;
        }

        return key is not null && PluginConfigHelper.IsSecretKey(key) && !string.IsNullOrWhiteSpace(s)
            ? Mask
            : Redact(s);
    }
}
