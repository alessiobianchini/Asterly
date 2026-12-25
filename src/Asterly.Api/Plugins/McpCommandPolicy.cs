using System.Text.Json;
using Asterly.Api.Data;
using Asterly.Api.Orchestration;

namespace Asterly.Api.Plugins;

internal static class McpCommandPolicy
{
    internal const string AllowedCommandsKey = "Plugins:Mcp:AllowedCommands";
    internal const string SnapshotKey = "Plugins:Mcp:InternalAllowedCommandsSnapshot";
    internal const string RefusalMessage = $"MCP command is not allowed by {AllowedCommandsKey}.";

    internal static string Capture(IConfiguration configuration) => JsonSerializer.Serialize(ReadConfiguredList(configuration));

    internal static bool IsAllowed(IConfiguration? configuration, string? target)
    {
        if (configuration is null || string.IsNullOrWhiteSpace(target))
        {
            return true;
        }

        target = target.Trim();
        if (Uri.TryCreate(target, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            return true;
        }

        var commands = ResolveAllowed(configuration);
        if (commands is null)
        {
            return true;
        }

        var parts = McpPluginProvider.SplitCommandLine(target);
        return parts.Count > 0 && commands.Contains(parts[0],
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    }

    /// <summary>Whether an administrator restricted the command list at all, which is what makes it locked (#881).</summary>
    internal static bool IsConfigured(IConfiguration configuration) => ReadConfiguredList(configuration) is not null;

    /// <summary>
    /// The list <see cref="IsAllowed"/> compares against, resolved once so the enforcement and the contract the
    /// settings UI reads cannot drift: the pinned snapshot when there is one, the live configured list otherwise
    /// (#930). Null means the policy restricts no command at all, which is a different answer from an empty list.
    /// </summary>
    internal static string[]? ResolveAllowed(IConfiguration configuration) =>
        configuration[SnapshotKey] is { } snapshot
            ? JsonSerializer.Deserialize<string[]>(snapshot)
            : ReadConfiguredList(configuration);

    private static string[]? ReadConfiguredList(IConfiguration configuration)
    {
        var section = configuration.GetSection(AllowedCommandsKey);
        var children = section.GetChildren().ToArray();
        var mentioned = children.Length > 0 || configuration.AsEnumerable().Any(
            pair => pair.Key.Equals(AllowedCommandsKey, StringComparison.OrdinalIgnoreCase));
        if (!mentioned)
        {
            return null;
        }

        if (!string.IsNullOrEmpty(section.Value) || children.Any(child =>
            !int.TryParse(child.Key, out var index) || index < 0 ||
            string.IsNullOrWhiteSpace(child.Value) || child.GetChildren().Any()))
        {
            return [];
        }

        return children.Select(child => child.Value!.Trim()).ToArray();
    }

    internal static async Task RecordDenialAsync(AsterlyDbContext db, string target, string? clientIp, CancellationToken ct)
    {
        db.AuditEntries.Add(AuditLog.Create(
            "plugin.mcp_policy_denied", null, null, target, "denied",
            $"MCP command refused by {AllowedCommandsKey}.", clientIp: clientIp));
        await db.SaveChangesAsync(ct);
    }
}
