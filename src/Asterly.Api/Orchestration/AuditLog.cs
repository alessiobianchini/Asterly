using System.Text.Json;
using System.Text.Json.Nodes;
using Asterly.Api.Data;
using Asterly.Api.Plugins;

namespace Asterly.Api.Orchestration;

/// <summary>
/// Builds <see cref="AuditEntry"/> rows. Tool arguments are redacted with the same rules used for plugin
/// configuration (keys containing token/secret/password/apikey/credential...) and truncated.
/// </summary>
internal static class AuditLog
{
    internal const int MaxDetailChars = 4000;
    internal const string SystemActor = "system";

    internal static AuditEntry Create(
        string action,
        Guid? roomId,
        string? botName,
        string target,
        string outcome,
        string? detail,
        string? actor = null,
        string? clientIp = null,
        Guid? runId = null) => new()
    {
        Id = Guid.NewGuid(),
        CreatedAt = DateTimeOffset.UtcNow,
        Action = action,
        ChatRoomId = roomId,
        RunId = runId,
        BotName = botName,
        Target = target,
        Outcome = outcome,
        Detail = Truncate(detail ?? string.Empty),
        Actor = actor,
        OsUser = Environment.UserName,
        ClientIp = clientIp
    };

    internal static string RedactArguments(IDictionary<string, object?>? arguments) =>
        SecretRedactor.RedactArguments(arguments);

    /// <summary>
    /// Builds the <c>tool.call</c> detail (#609): the plugin that provided the tool comes <em>first</em>, ahead of
    /// the redacted arguments, so a call whose arguments exceed <see cref="MaxDetailChars"/> and get truncated
    /// still reports which plugin ran. Unknown plugins are recorded as <see cref="UnknownPlugin"/>.
    /// <para>
    /// #808 adds <c>pluginId</c>, which is what usage is grouped by. It goes <em>second</em> on purpose: the name
    /// must stay first so a truncated entry still names its plugin, and the id is only needed when the name is
    /// ambiguous (after a rename), which truncation already excludes.
    /// </para>
    /// </summary>
    internal static string ToolCallDetail(string? pluginName, IDictionary<string, object?>? arguments, Guid? pluginId = null)
    {
        var detail = new JsonObject { [PluginDetailKey] = string.IsNullOrWhiteSpace(pluginName) ? UnknownPlugin : pluginName };
        if (pluginId is { } id && id != Guid.Empty)
        {
            detail[PluginIdDetailKey] = id.ToString();
        }

        if (JsonNode.Parse(RedactArguments(arguments)) is JsonObject args)
        {
            foreach (var property in args)
            {
                // A tool argument literally named "plugin" or "pluginId" must not overwrite the attribution:
                // it would be reported as the plugin that provided the tool.
                if (string.Equals(property.Key, PluginDetailKey, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(property.Key, PluginIdDetailKey, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                detail[property.Key] = property.Value?.DeepClone();
            }
        }

        return detail.ToJsonString(DetailJson);
    }

    private static readonly JsonSerializerOptions DetailJson = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    internal const string UnknownPlugin = "unknown";

    /// <summary>The <c>tool.call</c> detail key holding the plugin that provided the tool (#609).</summary>
    internal const string PluginDetailKey = "plugin";

    /// <summary>
    /// The <c>tool.call</c> detail key holding the plugin's stable id (#808). Written only when the plugin is
    /// known; it is what usage is grouped by, because <see cref="PluginDetailKey"/> alone splits a plugin's
    /// history when it is renamed and merges two different plugins that share a name after delete/re-add.
    /// </summary>
    internal const string PluginIdDetailKey = "pluginId";

    internal static AuditForwardedEntry Forwardable(AuditEntry entry)
    {
        var target = entry.Action.StartsWith("approval.", StringComparison.OrdinalIgnoreCase) &&
                     !string.Equals(entry.Action, "approval.taint", StringComparison.OrdinalIgnoreCase)
            ? "(approval)"
            : IsIdentifier(entry.Target) ? entry.Target : "(redacted)";
        var outcome = entry.Outcome.Split(':', 2)[0].Trim();
        if (!SafeOutcomes.Contains(outcome))
        {
            outcome = "(other)";
        }

        return new AuditForwardedEntry(
            entry.CreatedAt, SecretRedactor.Redact(entry.Action), SecretRedactor.Redact(target),
            SecretRedactor.Redact(outcome),
            entry.BotName is null ? null : SecretRedactor.Redact(entry.BotName),
            entry.Actor is not null ? SecretRedactor.Redact(entry.Actor)
                : entry.OsUser is not null ? "os:" + SecretRedactor.Redact(entry.OsUser) : null,
            entry.ChatRoomId, entry.RunId,
            entry.DeviceLabel is null ? null : SecretRedactor.Redact(entry.DeviceLabel));
    }

    private static readonly HashSet<string> SafeOutcomes = new(StringComparer.OrdinalIgnoreCase)
    {
        "accepted", "allow", "allowed", "approved", "blocked", "cancelled", "cancelled_active_run", "cleared",
        "created", "deleted", "demoted_default", "denied", "disabled", "done", "enabled", "escalate", "expired",
        "failed", "imported", "none_found", "rejected", "removed", "refused", "started", "stopped", "succeeded",
        "success", "updated",
    };

    private static bool IsIdentifier(string value) =>
        value.Length is > 0 and <= 128 &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.' or ':');

    private static string Truncate(string value) =>
        value.Length > MaxDetailChars ? value[..MaxDetailChars] + "..." : value;
}
