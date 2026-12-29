using Asterly.Api.Agents;
using Asterly.Api.Data;
using Asterly.Api.Security;
using Asterly.Api.Plugins;

namespace Asterly.Api.Orchestration;

/// <summary>
/// The configuration keys that are not the local user's to change, so the settings UI can render them as managed
/// (#830, #881). "Locked" means the same thing it means to the enforcement: the value came from a channel that holds
/// against the user-writable "appsettings.user.json" - the install folder, the environment, the command line - which
/// is exactly the set of sources <see cref="AsterlyHost.AddUserConfigurationFile"/> reads before it layers that file
/// and pins what they answered. A key the user file itself mentions is therefore not locked: it is a choice the user
/// can lift by editing the file again, and labelling it managed would advertise a lock that does not exist.
/// Derived, never stored: no table and no migration, and removing the administrator's setting removes the lock on the
/// next start with nothing to clean up.
/// </summary>
public sealed record LockedSettings(IReadOnlyList<string> Keys, ApprovalPolicy? MinimumPolicy)
{
    /// <summary>
    /// The commands an MCP server may be pointed at when <see cref="McpCommandPolicy.AllowedCommandsKey"/> is locked,
    /// otherwise null (#930). Published rather than guessed at the UI: the plugin editor needs it to warn before a save
    /// the server would refuse, and only the enforcement's own resolver knows which source answered.
    /// </summary>
    public IReadOnlyList<string>? McpAllowedCommands { get; init; }

    /// <summary>
    /// Whether this install refuses MCP endpoints on loopback or private addresses (#942). Derived here, at the same
    /// capture and from the same resolver <see cref="McpCommandPolicy.IsAllowed"/> decides with, rather than at the
    /// settings endpoint: a live read in the endpoint would advertise a rule that enforcement had already stopped
    /// applying, which is the drift #930 removed. False everywhere the allowlist is not locked, so an install nobody
    /// restricted reports exactly what it did before this rule existed.
    /// </summary>
    public bool McpEgressRestricted { get; init; }

    /// <summary>What an install nobody restricted reports: empty, never null, so no consumer needs a null branch.</summary>
    public static LockedSettings None { get; } = new([], null);

    /// <summary>
    /// Captures the locked keys from a configuration made of the sources that hold against the user file. Each policy
    /// answers for itself, so a key that is mentioned but unreadable counts as locked exactly where that policy
    /// already fails closed (#852 for the floor, #680 for Turbo Mode).
    /// </summary>
    public static LockedSettings Capture(IConfiguration? configuration)
    {
        // Nothing to read is not a locked install: a container that supplied no configuration knows nothing about
        // what the administrator pinned, and claiming a lock would be the fail-open lie in the other direction.
        if (configuration is null)
        {
            return None;
        }

        var keys = new List<string>(3);

        // Restrict-only, exactly like the host's pin (#829 AC3): a floor of None restricts nothing, and a key that
        // cannot be read counts as a lock because that is what ApprovalPolicyFloor does with it (#852). TryResolve
        // is asked instead of Resolve so the two answers cannot drift apart on an unreadable value.
        var hasFloor = ApprovalPolicyFloor.TryResolve(configuration, out var floor);
        if (!hasFloor || floor != ApprovalPolicyFloor.NoFloor)
        {
            keys.Add(ApprovalPolicyFloor.MinimumPolicyKey);
        }

        // Only the restrictive direction of the Turbo switch is a lock: "true" still lets the user turn it off.
        if (!TurboModePolicy.IsAllowed(configuration))
        {
            keys.Add(TurboModePolicy.AllowedKey);
        }

        // Resolved unconditionally, through the same resolver IsAllowed compares against, so the published list can
        // never disagree with what the save endpoint refuses - including the shape where a snapshot was pinned while
        // the live key is absent, where a conditional read here would publish "no policy" and the refusal would arrive
        // as an unexplained 400 (#930). Null means no command is restricted; an empty list means "no stdio command at
        // all", and those two answers stay distinguishable on the wire.
        var mcpCommands = McpCommandPolicy.ResolveAllowed(configuration);
        if (McpCommandPolicy.IsConfigured(configuration))
        {
            keys.Add(McpCommandPolicy.AllowedCommandsKey);
        }

        // Issue 1004: locked as soon as an administrator restricted the hosts at all, including the restriction a
        // malformed list or an unreadable policy source falls back to (deny everything), because that is what the
        // enforcement applies.
        if (LlmEndpointPolicy.IsConfigured(configuration))
        {
            keys.Add(LlmEndpointPolicy.AllowedHostsKey);
        }

        // Issue 1004: only the restrictive direction is a lock, as for Turbo Mode. "Updates:Enabled" of 1 changes
        // nothing, and a policy that failed closed reports as managed because updates really are off.
        if (UpdatePolicy.IsDisabled(configuration))
        {
            keys.Add(UpdatePolicy.EnabledKey);
        }

        // Issue 1004: remote access can only be pinned off, so a lock always means "not reachable from the network".
        if (RemoteAccessPolicy.IsForbidden(configuration))
        {
            keys.Add(RemoteAccessPolicy.AllowRemoteKey);
        }

        // Issue 1004: forwarding can only be forced on, so a lock always means "forwarded to the event log here".
        if (AuditForwardingPolicy.IsForced(configuration))
        {
            keys.Add(AuditForwardingPolicy.EnabledKey);
        }

        // No floor is reported as null, not as None, so the UI can tell "this install restricts nothing" from
        // "the floor is None", which are different answers to give an operator. An unreadable value resolves to
        // CriticalOnly, which restricts, so it is reported the way the enforcement applies it (#852).
        return new(keys, floor == ApprovalPolicyFloor.NoFloor ? null : floor)
        {
            McpAllowedCommands = mcpCommands,
            // Same resolver, same moment: the sentence the editor shows and the 400 the save returns are derived from
            // one answer, so neither can claim a rule the other does not enforce (#942).
            McpEgressRestricted = McpCommandPolicy.IsEgressRestricted(configuration),
        };
    }

    public bool IsLocked(string key) =>
        Keys.Any(locked => string.Equals(locked, key, StringComparison.OrdinalIgnoreCase));
}
