namespace Asterly.Api.Security;

/// <summary>
/// Remote access, with the machine policy on top (<c>Access:AllowRemote</c>, issue 1004). The policy can only close
/// it: a REG_DWORD of 0 pins remote access off against every other source, and 1 is malformed because a policy
/// must not be a way to grant exposure. The pin is a snapshot read before the user file and put back after it, and
/// the answer is read from the snapshot first, so a source added after the policy - an environment variable, the
/// command line - cannot set the live key back to true.
/// </summary>
internal static class RemoteAccessPolicy
{
    internal const string AllowRemoteKey = "Access:AllowRemote";
    internal const string ForbiddenSnapshotKey = "Access:InternalRemoteForbiddenSnapshot";

    /// <summary>True when the machine policy (or its fail-closed fallback) forbids remote access.</summary>
    internal static bool IsForbidden(IConfiguration configuration) =>
        string.Equals(configuration[ForbiddenSnapshotKey], "true", StringComparison.Ordinal);

    /// <summary>Whether remote access is allowed: never while the policy forbids it, the configured value otherwise.</summary>
    internal static bool IsAllowed(IConfiguration configuration) =>
        !IsForbidden(configuration) && configuration.GetValue<bool>(AllowRemoteKey);
}
