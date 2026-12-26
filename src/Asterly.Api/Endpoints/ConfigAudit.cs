using System.Text.Json;
using Asterly.Api.Data;
using Asterly.Api.Orchestration;
using Asterly.Api.Plugins;

namespace Asterly.Api.Endpoints;

/// <summary>
/// Writes the audit entries for configuration changes (issue 583). Every successful create, update or delete on
/// a bot, plugin, LLM endpoint or the app settings records exactly one entry, naming the fields that actually
/// changed with their old and new values. Secret fields are named but never valued: the entry says
/// <c>apikey: changed</c>, not the key.
/// </summary>
internal static class ConfigAudit
{
    /// <summary>Field names whose value must never reach the audit log, whatever the caller passes.</summary>
    internal static readonly HashSet<string> SecretFields = new(StringComparer.OrdinalIgnoreCase)
    {
        nameof(BotDefinition.ApiKeyOverride),
        nameof(LlmEndpoint.ApiKey),
        nameof(PluginRegistryEntry.ConfigJson)
    };

    /// <summary>
    /// Fields whose value is a URL or a command line, either of which can carry a credential in its query string,
    /// its userinfo or an argument. The entry shows host and path only; anything else in the value is dropped
    /// (issue 583 finding F2: <c>SecretRedactor</c> masks by shape, and an opaque token has no shape).
    /// </summary>
    internal static readonly HashSet<string> UrlOrCommandLineFields = new(StringComparer.OrdinalIgnoreCase)
    {
        nameof(BotDefinition.BaseUrlOverride),
        nameof(LlmEndpoint.BaseUrl),
        nameof(PluginRegistryEntry.EndpointOrCommand)
    };

    /// <summary>
    /// Keys inside <see cref="PluginRegistryEntry.ConfigJson"/> whose value is a decision worth reading back from
    /// the audit log, so it is shown as well as named (issue 623). A value that is a URL or a command line is still
    /// reduced to its target. Every other key — including <c>email</c> and <c>allowedWorkspaces</c> — is named only:
    /// audit rows live in the database that is unencrypted at rest, and a credential can be parked under any name.
    /// </summary>
    internal static readonly HashSet<string> ValuedConfigKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "skipPermissions",
        "timeoutSeconds",
        "command"
    };

    /// <summary>How many key paths one entry may name, so a huge blob cannot outgrow the audit detail column.</summary>
    private const int MaxConfigKeyEntries = 24;

    /// <summary>
    /// <paramref name="after"/> are snapshots of the same field names; a field missing from
    /// <paramref name="before"/> (a create) reads as "(new)". Returns the entry so the caller can add it
    /// before <c>SaveChangesAsync</c>.
    /// </summary>
    internal static AuditEntry Change(
        string action,
        string target,
        IReadOnlyDictionary<string, string?> before,
        IReadOnlyDictionary<string, string?> after,
        HttpContext httpContext,
        Guid? roomId = null,
        string? botName = null,
        string outcome = "updated",
        IEnumerable<string>? extraSecretFields = null)
    {
        var detail = Describe(before, after, extraSecretFields);
        return AuditLog.Create(
            action,
            roomId,
            botName,
            target,
            outcome,
            detail: detail,
            clientIp: httpContext.Connection.RemoteIpAddress?.ToString());
    }

    /// <summary>One entry for a request that removed <paramref name="target"/>, recording what it was.</summary>
    internal static AuditEntry Removed(
        string action,
        string target,
        IReadOnlyDictionary<string, string?> before,
        HttpContext httpContext,
        string? botName = null,
        IEnumerable<string>? extraSecretFields = null)
    {
        // Every field of a deleted row goes from its value to nothing; secrets stay valued-free.
        var after = before.ToDictionary(kv => kv.Key, _ => (string?)null);
        return Change(action, target, before, after, httpContext, botName: botName, outcome: "deleted",
            extraSecretFields: extraSecretFields);
    }

    /// <summary>Field names that differ between two snapshots, with their old and new values.</summary>
    internal static string Describe(
        IReadOnlyDictionary<string, string?> before,
        IReadOnlyDictionary<string, string?> after,
        IEnumerable<string>? extraSecretFields = null)
    {
        ISet<string> secrets;
        if (extraSecretFields is null)
        {
            secrets = SecretFields;
        }
        else
        {
            secrets = new HashSet<string>(SecretFields, StringComparer.OrdinalIgnoreCase);
            foreach (var field in extraSecretFields)
            {
                secrets.Add(field);
            }
        }

        var changes = new List<string>();
        foreach (var (field, newValue) in after)
        {
            var hadValue = before.TryGetValue(field, out var oldValue);
            if (hadValue && string.Equals(oldValue, newValue, StringComparison.Ordinal))
            {
                continue;
            }

            if (string.Equals(field, nameof(PluginRegistryEntry.ConfigJson), StringComparison.OrdinalIgnoreCase))
            {
                // The blob as a whole is masked, but the keys inside it are decisions: name the ones that moved and
                // value only the allowlisted non-secret ones (issue 623).
                changes.AddRange(DescribeConfigJson(oldValue, hadValue, newValue));
            }
            else if (secrets.Contains(field))
            {
                var wasSet = !string.IsNullOrEmpty(oldValue);
                changes.Add($"{field}: {(hadValue && wasSet ? "changed" : "set")}");
            }
            else if (UrlOrCommandLineFields.Contains(field))
            {
                changes.Add($"{field}: {DescribeAddress(oldValue, hadValue)} -> {DescribeAddress(newValue)}");
            }
            else
            {
                changes.Add($"{field}: {ShowOld(oldValue, hadValue)} -> {Show(newValue)}");
            }
        }

        return changes.Count == 0 ? "no fields changed" : SecretRedactor.Redact(string.Join("; ", changes));
    }

    internal static Dictionary<string, string?> Snapshot(BotDefinition bot) => new(StringComparer.OrdinalIgnoreCase)
    {
        [nameof(BotDefinition.Name)] = bot.Name,
        [nameof(BotDefinition.RoleDescription)] = bot.RoleDescription,
        [nameof(BotDefinition.SystemPrompt)] = bot.SystemPrompt,
        [nameof(BotDefinition.IsEnabled)] = Flag(bot.IsEnabled),
        [nameof(BotDefinition.AvatarIcon)] = bot.AvatarIcon,
        [nameof(BotDefinition.AvatarColor)] = bot.AvatarColor,
        [nameof(BotDefinition.LlmEndpointId)] = Id(bot.LlmEndpointId),
        [nameof(BotDefinition.BaseUrlOverride)] = bot.BaseUrlOverride,
        [nameof(BotDefinition.ApiKeyOverride)] = bot.ApiKeyOverride,
        [nameof(BotDefinition.ModelIdOverride)] = bot.ModelIdOverride,
        [nameof(BotDefinition.ApprovalPolicy)] = bot.ApprovalPolicy.ToString(),
        [nameof(BotDefinition.PluginBindingsJson)] = bot.PluginBindingsJson,
        [nameof(BotDefinition.McpServerIdsJson)] = bot.McpServerIdsJson,
        [nameof(BotDefinition.SkillProfile)] = bot.SkillProfile,
        [nameof(BotDefinition.DefaultSkillsEnabled)] = Flag(bot.DefaultSkillsEnabled),
        [nameof(BotDefinition.SkillOverridesJson)] = bot.SkillOverridesJson
    };

    internal static Dictionary<string, string?> Snapshot(PluginRegistryEntry plugin) => new(StringComparer.OrdinalIgnoreCase)
    {
        [nameof(PluginRegistryEntry.Name)] = plugin.Name,
        [nameof(PluginRegistryEntry.Kind)] = plugin.Kind,
        [nameof(PluginRegistryEntry.EndpointOrCommand)] = plugin.EndpointOrCommand,
        [nameof(PluginRegistryEntry.IsEnabled)] = Flag(plugin.IsEnabled),
        [nameof(PluginRegistryEntry.ConfigJson)] = plugin.ConfigJson
    };

    internal static Dictionary<string, string?> Snapshot(LlmEndpoint endpoint) => new(StringComparer.OrdinalIgnoreCase)
    {
        [nameof(LlmEndpoint.Name)] = endpoint.Name,
        [nameof(LlmEndpoint.Provider)] = endpoint.Provider.ToString(),
        [nameof(LlmEndpoint.BaseUrl)] = endpoint.BaseUrl,
        [nameof(LlmEndpoint.ApiKey)] = endpoint.ApiKey,
        [nameof(LlmEndpoint.ModelId)] = endpoint.ModelId,
        [nameof(LlmEndpoint.ApiVersion)] = endpoint.ApiVersion,
        [nameof(LlmEndpoint.IsDefault)] = Flag(endpoint.IsDefault),
        [nameof(LlmEndpoint.MaxTokensPerRun)] = endpoint.MaxTokensPerRun?.ToString()
    };

    internal static Dictionary<string, string?> Snapshot(AppSetting setting) => new(StringComparer.OrdinalIgnoreCase)
    {
        [nameof(AppSetting.Value)] = setting.Value
    };

    private static string? Flag(bool value) => value ? "true" : "false";

    private static string? Id(Guid? value) => value?.ToString();

    private static string ShowOld(string? value, bool hadValue) =>
        hadValue ? Show(value) : "(new)";

    /// <summary>
    /// The keys inside a plugin's <c>ConfigJson</c> that differ between two snapshots, named by their path in the
    /// tree (issue 623). Only <see cref="ValuedConfigKeys"/> carry a value, and even those lose it when the value is
    /// a URL or a command line, which can be the credential itself.
    /// </summary>
    private static List<string> DescribeConfigJson(string? oldValue, bool hadValue, string? newValue)
    {
        var before = FlattenConfig(oldValue);
        var after = FlattenConfig(newValue);
        if (before.Count == 0 && after.Count == 0)
        {
            // Nothing nameable on either side (unreadable or absent blob): say the field moved rather than list keys.
            return [$"ConfigJson: {(hadValue && !string.IsNullOrEmpty(oldValue) ? "changed" : "set")}"];
        }

        var changes = new List<string>();
        foreach (var path in before.Keys.Concat(after.Keys).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            var hadOld = before.TryGetValue(path, out var oldLeaf);
            var hasNew = after.TryGetValue(path, out var newLeaf);
            if (hadOld && hasNew && oldLeaf.Equals(newLeaf))
            {
                continue;
            }

            var key = path[(path.LastIndexOf('.') + 1)..];
            if (ValuedConfigKeys.Contains(key) && !PluginConfigHelper.IsSecretKey(key))
            {
                changes.Add($"{path}: {(hadOld ? ConfigValueText(oldLeaf) : "(new)")} -> {(hasNew ? ConfigValueText(newLeaf) : "(none)")}");
            }
            else
            {
                // Named, never valued: an auditor needs to see that the key moved, and a credential can sit under
                // any name, so the value stays where it is.
                changes.Add($"{path}: {(hadOld ? (hasNew ? "changed" : "removed") : "set")}");
            }
        }

        if (changes.Count > MaxConfigKeyEntries)
        {
            var hidden = changes.Count - MaxConfigKeyEntries;
            changes = changes[..MaxConfigKeyEntries].ToList();
            changes.Add($"… {hidden} more keys changed");
        }

        return changes;
    }

    /// <summary>Every leaf of a config blob, keyed by its <c>ConfigJson.a.b</c> path; objects recurse, arrays are leaves.</summary>
    private static Dictionary<string, ConfigLeaf> FlattenConfig(string? configJson)
    {
        var leaves = new Dictionary<string, ConfigLeaf>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(configJson))
        {
            return leaves;
        }

        try
        {
            using var doc = JsonDocument.Parse(configJson);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                AddConfigLeaves("ConfigJson", doc.RootElement, leaves);
            }
        }
        catch (JsonException)
        {
            // Endpoints validate syntax on write; an unreadable blob falls back to the whole-field wording.
        }

        return leaves;
    }

    private static void AddConfigLeaves(string prefix, JsonElement obj, Dictionary<string, ConfigLeaf> leaves)
    {
        foreach (var property in obj.EnumerateObject())
        {
            var path = $"{prefix}.{property.Name}";
            if (property.Value.ValueKind == JsonValueKind.Object)
            {
                AddConfigLeaves(path, property.Value, leaves);
            }
            else
            {
                // Captured as text so it stays valid after the JsonDocument is disposed.
                leaves[path] = new ConfigLeaf(property.Value.ValueKind,
                    property.Value.ValueKind == JsonValueKind.String ? property.Value.GetString() ?? string.Empty : property.Value.GetRawText());
            }
        }
    }

    private static string ConfigValueText(ConfigLeaf leaf) => leaf.Kind switch
    {
        JsonValueKind.String => IsAddressShaped(leaf.Text) ? DescribeAddress(leaf.Text) : Show(leaf.Text),
        JsonValueKind.True => Show("true"),
        JsonValueKind.False => Show("false"),
        JsonValueKind.Number => Show(leaf.Text),
        JsonValueKind.Null => "(none)",
        _ => PluginConfigHelper.RedactedPlaceholder,
    };

    /// <summary>True when a value is a URL or a command line, either of which can carry the credential in it.</summary>
    private static bool IsAddressShaped(string value) =>
        !string.IsNullOrEmpty(value) &&
        (Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
         || value.Contains(' ') || value.Contains('='));

    /// <summary>A config leaf reduced to its kind and text, so nothing outlives the parsed document.</summary>
    private readonly record struct ConfigLeaf(JsonValueKind Kind, string Text);


    /// <summary>
    /// A URL or command line reduced to the part that identifies the target: scheme, host and path, with the query
    /// string and any userinfo dropped, because either can be the credential itself. A command line that is not a
    /// URL keeps only its executable, so <c>node server.js --token=abc</c> audits as <c>node ***</c>.
    /// Also the reduction a refused MCP registration is audited with (#943): two reductions of the same value drift,
    /// which is the exact shape of the #930 bug, so the refusal path calls this rather than copying the rule.
    /// </summary>
    internal static string DescribeAddress(string? value, bool hadValue = true)
    {
        if (!hadValue)
        {
            return "(new)";
        }

        if (string.IsNullOrEmpty(value))
        {
            return "(none)";
        }

        if (Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            var path = uri.AbsolutePath.TrimEnd('/');
            var query = string.IsNullOrEmpty(uri.Query) ? string.Empty : " ?" + PluginConfigHelper.RedactedPlaceholder;
            return $"\"{uri.Scheme}://{uri.Host}{path}{query}\"";
        }

        var executable = value.Trim().Split([' ', '\t'], 2, StringSplitOptions.TrimEntries)[0];
        return $"\"{executable} {PluginConfigHelper.RedactedPlaceholder}\"";
    }

    private static string Show(string? value) => value switch
    {
        null or "" => "(none)",
        { Length: > 200 } truncated => $"\"{truncated[..200]}…\"",
        var scalar => $"\"{scalar}\""
    };
}
