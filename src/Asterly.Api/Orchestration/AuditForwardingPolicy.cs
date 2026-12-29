namespace Asterly.Api.Orchestration;

/// <summary>
/// Forwarding of audit entries to the Windows event log (<c>Audit:EventLog:Enabled</c>) with the machine policy on
/// top (issue 1004). The policy can only switch it on: a REG_DWORD of 1 forces forwarding, and 0 is malformed
/// because "stop forwarding" is not something this setting offers an administrator. For audit the closed answer is
/// "on": a machine whose policy source could not be read keeps recording where IT collects it. The pin is a
/// snapshot read before the user file and put back after it, and it is read first, so the user file or a later
/// source cannot turn forwarding off.
/// </summary>
internal static class AuditForwardingPolicy
{
    internal const string EnabledKey = "Audit:EventLog:Enabled";
    internal const string ForcedSnapshotKey = "Audit:EventLog:InternalForcedSnapshot";

    /// <summary>True when the machine policy (or its fail-closed fallback) forces forwarding on.</summary>
    internal static bool IsForced(IConfiguration configuration) =>
        string.Equals(configuration[ForcedSnapshotKey], "true", StringComparison.Ordinal);
}
