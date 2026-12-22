using Asterly.Api.Orchestration;

namespace Asterly.Api.Tests;

/// <summary>
/// Issue #906: <see cref="Asterly.AsterlyHost.BuildWebApplicationAsync(string[], Action{Microsoft.AspNetCore.Builder.WebApplicationBuilder}?, CancellationToken)"/>
/// forwards <c>null</c> registry values, and <see cref="MachinePolicy.ApplyRegistry"/> then opens the real
/// <c>HKLM\SOFTWARE\Policies\Asterly</c>. A host-building test that does not override that reads machine state: an
/// unrelated policy value on the runner (or on a developer's machine) fails closed and silently changes what the
/// other configuration sources are allowed to say, so the same commit is green on one box and red on another.
/// Every such test passes <see cref="Absent"/> explicitly.
/// </summary>
internal static class TestMachinePolicy
{
    /// <summary>
    /// Registry values that stand for "this machine has no Asterly policy", which is what a test that does not
    /// exercise machine policy means. Resolved by <see cref="MachinePolicy.ApplyRegistry"/> to
    /// <see cref="MachinePolicy.RegistryStatus.Absent"/> without touching the hive.
    /// </summary>
    public static IReadOnlyDictionary<string, MachinePolicy.RegistryValue> Absent { get; } =
        new Dictionary<string, MachinePolicy.RegistryValue>(StringComparer.OrdinalIgnoreCase);
}
