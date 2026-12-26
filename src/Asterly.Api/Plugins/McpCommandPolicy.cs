using System.Text.Json;
using Asterly.Api.Data;
using Asterly.Api.Endpoints;
using Asterly.Api.Orchestration;

namespace Asterly.Api.Plugins;

internal static class McpCommandPolicy
{
    internal const string AllowedCommandsKey = "Plugins:Mcp:AllowedCommands";
    internal const string SnapshotKey = "Plugins:Mcp:InternalAllowedCommandsSnapshot";
    internal const string RefusalMessage = $"MCP command is not allowed by {AllowedCommandsKey}.";

    /// <summary>
    /// The administrator's escape hatch for the loopback/private-address rule (#942). Default false: a locked install
    /// bounds private endpoints as well as commands. Read through the pinned answer, never the live key, so the file
    /// next to the database that the local user can write cannot lift it (#691).
    /// </summary>
    internal const string PrivateUrlOptOutKey = "Plugins:Mcp:AllowPrivateUrlEndpoints";
    internal const string PrivateUrlOptOutSnapshotKey = "Plugins:Mcp:InternalAllowPrivateUrlEndpointsSnapshot";

    /// <summary>Why a URL endpoint was refused. Kept separate from <see cref="RefusalMessage"/>: the two answers name different keys.</summary>
    internal const string PrivateUrlRefusalMessage =
        $"MCP endpoint addresses on loopback or private networks are not allowed while {AllowedCommandsKey} is locked. " +
        $"An administrator can allow them with {PrivateUrlOptOutKey}.";

    internal static string Capture(IConfiguration configuration) => JsonSerializer.Serialize(ReadConfiguredList(configuration));

    /// <summary>The private-URL answer of the sources that hold against the user file, pinned the same way the command list is (#942).</summary>
    internal static string CapturePrivateUrlOptOut(IConfiguration configuration) =>
        ReadPrivateUrlOptOut(configuration).ToString().ToLowerInvariant();

    /// <summary>
    /// Whether this install currently refuses MCP endpoints on loopback or private addresses (#942). Published so the
    /// plugin editor cannot advertise a URL save the server would refuse: before this rule existed, and wherever an
    /// administrator opted out, an http/https endpoint is always a valid answer to a command allowlist, and #941's
    /// copy says exactly that. Derived from the same two reads <see cref="Evaluate"/> compares, so the sentence and
    /// the decision cannot drift.
    /// </summary>
    internal static bool IsEgressRestricted(IConfiguration configuration) =>
        ResolveAllowed(configuration) is not null && !ReadPrivateUrlOptOut(configuration);

    internal static bool IsAllowed(IConfiguration? configuration, string? target) =>
        Evaluate(configuration, target).Allowed;

    /// <summary>
    /// Why <see cref="IsAllowed"/> would refuse this target, or null when it allows it. One call to the same
    /// <see cref="Evaluate"/> that decides, so a 400 can never quote the wrong key for the rule that fired (#942):
    /// the two refusals name different settings, and a caller that guessed which one to show would be the drift bug
    /// #930 just removed, moved from the value into the sentence.
    /// </summary>
    internal static string? RefusalReason(IConfiguration? configuration, string? target) =>
        Evaluate(configuration, target).Refusal;

    /// <summary>
    /// The whole decision, in one place. The URL rule engages only when a command list is actually locked, which is
    /// what makes #942 non-breaking: an install nobody restricted answers exactly as it did before this rule existed.
    /// </summary>
    private static (bool Allowed, string? Refusal) Evaluate(IConfiguration? configuration, string? target)
    {
        if (configuration is null || string.IsNullOrWhiteSpace(target))
        {
            return (true, null);
        }

        target = target.Trim();
        if (Uri.TryCreate(target, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            // #942: the list bounds commands, and until now nothing bounded where an MCP server could point. Once a
            // list is configured, loopback and private addresses are refused unless an administrator opted out.
            if (ResolveAllowed(configuration) is null || !IsPrivateAddressHost(uri.Host) ||
                ReadPrivateUrlOptOut(configuration))
            {
                return (true, null);
            }

            return (false, PrivateUrlRefusalMessage);
        }

        var commands = ResolveAllowed(configuration);
        if (commands is null)
        {
            return (true, null);
        }

        var parts = McpPluginProvider.SplitCommandLine(target);
        return parts.Count > 0 && commands.Contains(parts[0],
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
            ? (true, null)
            : (false, RefusalMessage);
    }

    /// <summary>
    /// Whether the address an endpoint names is loopback or a private range, decided from the text alone. No DNS
    /// lookup and no probe: resolving a hostname to classify it would turn a settings validation into a request the
    /// local user controls (#942 constraint 3), so <c>http://internal.corp</c> is deliberately not caught here.
    /// </summary>
    internal static bool IsPrivateAddressHost(string host)
    {
        // A trailing dot is the root label, not a different host: "localhost." and "127.0.0.1." are the same
        // endpoints typed a second way (#947), and a text-only rule that missed the spelling would be bypassed by it.
        var trimmed = host.Trim('[', ']');
        if (trimmed.EndsWith('.', StringComparison.Ordinal))
        {
            trimmed = trimmed[..^1];
        }

        if (string.Equals(trimmed, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // RFC 6761 reserves the whole .localhost suffix for loopback, so a resolver is not consulted for it: names
        // under it are this machine by definition. The check is on the label boundary, so neither "mylocalhost"
        // nor "localhost.example.com" is caught.
        if (trimmed.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!System.Net.IPAddress.TryParse(trimmed, out var address))
        {
            return false;
        }

        // ::ffff:127.0.0.1 is loopback wearing an IPv6 spelling, and a policy that missed it would be bypassed by
        // typing the other form of the address it already refuses.
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        var bytes = address.GetAddressBytes();
        return bytes.Length == 4 ? IsPrivateIPv4(bytes) : IsPrivateIPv6(bytes);

        // Written as explicit ranges, not IPAddress.IsLoopback, so this list and the one in settingsLocks.ts can be
        // compared line by line (#930's lesson: two resolvers that each know "private" drift). 0.0.0.0/8 is here
        // because connecting to it reaches this machine, which is the whole class of endpoint this rule bounds.
        // 100.64.0.0/10 is carrier-grade NAT (#947): it has 10/8's problem, an address that names something inside
        // the network rather than the public internet a command allowlist was written to allow instead.
        static bool IsPrivateIPv4(byte[] b) =>
            b[0] is 0 or 10 or 127 || (b[0] == 169 && b[1] == 254) ||
            (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168) ||
            (b[0] == 100 && b[1] >= 64 && b[1] <= 127);

        static bool IsPrivateIPv6(byte[] b) =>
            // fc00::/7 unique-local. "::" (all zeroes) is deliberately absent: it is the unspecified address, and an
            // endpoint that names it is not naming an internal host. "::1" is.
            (b[0] & 0xFE) == 0xFC ||
            // fe80::/10 link-local (#947), the IPv6 counterpart of the 169.254/16 refused above: it is only ever
            // reachable from this segment, so it names this network, not the internet.
            (b[0] == 0xFE && (b[1] & 0xC0) == 0x80) ||
            (b[14] == 0 && b[15] == 1 && b.AsSpan(0, 14).IndexOfAnyExcept((byte)0) < 0);
    }

    /// <summary>
    /// The opt-out, from the pinned answer when startup wrote one. A pinned command snapshot with no pinned opt-out
    /// answer means the administrator never stated one, so the live key is not consulted: that key would be liftable
    /// by whoever can write appsettings.user.json (#691).
    /// </summary>
    private static bool ReadPrivateUrlOptOut(IConfiguration configuration)
    {
        if (configuration[PrivateUrlOptOutSnapshotKey] is { } pinned)
        {
            return ParseSwitch(pinned);
        }

        return configuration[SnapshotKey] is null && ParseSwitch(configuration[PrivateUrlOptOutKey]);

        // Anything that is not an explicit "true" is false: a garbled value must not open the gate it failed to set.
        static bool ParseSwitch(string? value) =>
            bool.TryParse(value, out var parsed) && parsed && !value.Contains(' ', StringComparison.Ordinal);
    }

    /// <summary>Which configuration keys hold the answers <see cref="IsAllowed"/> compares against (#942).</summary>
    internal static IEnumerable<string> EnforcementKeys => [AllowedCommandsKey, PrivateUrlOptOutKey];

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

    /// <summary>
    /// One entry per refused write or refused connect (#943). The refused value is what answers "which binary or
    /// endpoint did someone try to register", but it is also exactly the shape a credential hides in, so it reaches
    /// <c>Target</c> through the same reduction a successful save's detail uses: scheme/host/path for a URL, the
    /// executable alone for a command line. Before this, the callers passed the literal "mcp" or a plugin id and the
    /// row recorded nothing about the attempt. The plugin name goes in the detail, never in Target, so a row still
    /// names the attempted target when the write created nothing.
    /// </summary>
    internal static async Task RecordDenialAsync(
        AsterlyDbContext db, string? refusedTarget, string? pluginName, string? clientIp,
        CancellationToken ct, string? refusal = null)
    {
        // The reason is the one Evaluate actually gave, so an audit row never credits the command key for a refusal
        // the URL rule produced (#942). Falls back to the command sentence, which is what the command path says.
        var detail = refusal is null
            ? $"MCP command refused by {AllowedCommandsKey}."
            : $"MCP target refused: {refusal}";
        if (!string.IsNullOrWhiteSpace(pluginName))
        {
            detail += $" Plugin: {pluginName}.";
        }

        db.AuditEntries.Add(AuditLog.Create(
            "plugin.mcp_policy_denied", null, null,
            DescribeTarget(refusedTarget), "denied", detail, clientIp: clientIp));
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// The refused value in the shape the audit <c>Target</c> column may hold. <see cref="ConfigAudit"/> owns the
    /// reduction rule and returns it quoted, so the quotes are stripped here rather than copied into a second rule.
    /// </summary>
    private static string DescribeTarget(string? refusedTarget) =>
        ConfigAudit.DescribeAddress(refusedTarget).Trim('"');
}
