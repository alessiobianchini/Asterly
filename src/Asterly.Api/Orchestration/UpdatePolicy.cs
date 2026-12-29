namespace Asterly.Api.Orchestration;

/// <summary>
/// The administrator's switch for the update check (<c>Updates:Enabled</c>, REG_DWORD, issue 1004). Only a value of 0
/// does anything: it stops the automatic and the manual check, and the tray shows its existing "Updates managed by
/// IT" state. A value of 1 is accepted and changes nothing, so the per-machine rule (a machine-wide install never
/// self-updates) is not widened by it.
/// <para>
/// The desktop process must not depend on the API host to know this: a build that cannot start still looks for the
/// release that fixes it, so <see cref="IsDisabledByMachinePolicy()"/> reads the machine policy itself, through the
/// same parser the host uses, and the user-writable settings file is never consulted. The configuration snapshot
/// exists so the settings screen can report the setting as managed.
/// </para>
/// </summary>
public static class UpdatePolicy
{
    internal const string EnabledKey = "Updates:Enabled";
    internal const string DisabledSnapshotKey = "Updates:InternalDisabledByPolicySnapshot";

    /// <summary>
    /// Whether the machine policy turns the update check off. Malformed policy counts as off: a source nobody could
    /// read must not leave a download-and-install path open that an administrator may have meant to close.
    /// </summary>
    public static bool IsDisabledByMachinePolicy() => IsDisabledByMachinePolicy(null);

    internal static bool IsDisabledByMachinePolicy(IReadOnlyDictionary<string, MachinePolicy.RegistryValue>? values)
    {
        var configuration = new ConfigurationManager();
        MachinePolicy.ApplyRegistry(configuration, values);
        return IsDisabled(configuration);
    }

    /// <summary>The pinned answer: true only when the machine policy (or its fail-closed fallback) switched updates off.</summary>
    internal static bool IsDisabled(IConfiguration? configuration) =>
        string.Equals(configuration?[DisabledSnapshotKey], "true", StringComparison.Ordinal);
}
