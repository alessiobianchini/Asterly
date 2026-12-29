using Asterly.Api.Orchestration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Asterly.Api.Tests;

/// <summary>
/// Issue 1004: <c>Audit:EventLog:Enabled</c> through machine policy. Only 1 is accepted and it forces forwarding to
/// the Windows event log on; the user file cannot switch it off. 0 is malformed (a policy that stops forwarding is
/// not one this setting offers), and the closed answer for audit is "forwarding on".
/// </summary>
public sealed class AuditForwardingPolicyTests : IDisposable
{
    // Literal on purpose: ManagedSettingsKeyDriftTests pins the string against the code and the web mirror.
    private const string Key = "Audit:EventLog:Enabled";

    private readonly string _dir = Directory.CreateTempSubdirectory("asterly-1004-audit-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static Dictionary<string, MachinePolicy.RegistryValue> Registry(params (string Name, MachinePolicy.RegistryValue Value)[] values) =>
        values.ToDictionary(pair => pair.Name, pair => pair.Value, StringComparer.OrdinalIgnoreCase);

    private static MachinePolicy.RegistryValue DWord(int value) => new(MachinePolicy.RegistryValueType.DWord, value);

    [Fact]
    public void WithoutPolicyForwardingFollowsTheConfiguredValue()
    {
        Assert.False(AuditForwarder.IsEnabled(new ConfigurationBuilder().Build()));
        Assert.True(AuditForwarder.IsEnabled(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [Key] = "true" }).Build()));
        Assert.False(LockedSettings.Capture(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [Key] = "true" }).Build()).IsLocked(Key));
    }

    [Fact]
    public void OnePinsForwardingOnAgainstEveryOtherSourceEvenOnesAddedLater()
    {
        var configuration = new ConfigurationManager();
        configuration.AddInMemoryCollection(new Dictionary<string, string?> { [Key] = "false" });

        var outcome = MachinePolicy.ApplyRegistry(configuration, Registry((Key, DWord(1))));
        configuration.AddInMemoryCollection(new Dictionary<string, string?> { [Key] = "false" });

        Assert.Equal(MachinePolicy.RegistryStatus.Applied, outcome.Result);
        Assert.True(AuditForwarder.IsEnabled(configuration));
        Assert.True(LockedSettings.Capture(configuration).IsLocked(Key));
    }

    [Theory]
    [InlineData((int)MachinePolicy.RegistryValueType.DWord, 0)]
    [InlineData((int)MachinePolicy.RegistryValueType.DWord, 2)]
    [InlineData((int)MachinePolicy.RegistryValueType.String, "1")]
    public void AnythingButOneIsMalformedAndForwardingIsForcedOn(int kind, object value)
    {
        var configuration = new ConfigurationManager();
        configuration.AddInMemoryCollection(new Dictionary<string, string?> { [Key] = "false" });

        var outcome = MachinePolicy.ApplyRegistry(configuration, Registry((Key, new((MachinePolicy.RegistryValueType)kind, value))));

        Assert.Equal(MachinePolicy.RegistryStatus.Malformed, outcome.Result);
        Assert.Equal([Key], outcome.InvalidSettings);
        Assert.True(AuditForwarder.IsEnabled(configuration));
        Assert.True(LockedSettings.Capture(configuration).IsLocked(Key));
    }

    [Fact]
    public void AnUnrelatedRejectedValueAlsoForcesForwardingOn()
    {
        var configuration = new ConfigurationManager();

        MachinePolicy.ApplyRegistry(configuration, Registry(("Llm:ApiKey", new(MachinePolicy.RegistryValueType.String, "x"))));

        Assert.True(AuditForwarder.IsEnabled(configuration));
    }

    [Fact]
    public async Task UserFileCannotSwitchForwardingOffAndTheKeyReportsAsManaged()
    {
        File.WriteAllText(
            Path.Combine(_dir, "appsettings.user.json"),
            """{"Audit":{"EventLog":{"Enabled":false,"InternalForcedSnapshot":"false"}}}""");

        await using var app = await AsterlyHost.BuildWebApplicationAsync(
            [],
            builder => builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = $"Data Source={Path.Combine(_dir, "mafbot.db")}",
                ["DataProtection:KeysPath"] = Path.Combine(_dir, "keys"),
            }),
            cancellationToken: default,
            machinePolicyRegistryValues: Registry((Key, DWord(1))));

        Assert.True(app.Services.GetRequiredService<AuditForwarder>().Enabled);
        Assert.True(app.Services.GetRequiredService<LockedSettings>().IsLocked(Key));
    }

    [Fact]
    public async Task WithoutPolicyTheUserFileStillChoosesForwarding()
    {
        File.WriteAllText(Path.Combine(_dir, "appsettings.user.json"), """{"Audit":{"EventLog":{"Enabled":true}}}""");

        await using var app = await AsterlyHost.BuildWebApplicationAsync(
            [],
            builder => builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = $"Data Source={Path.Combine(_dir, "mafbot.db")}",
                ["DataProtection:KeysPath"] = Path.Combine(_dir, "keys"),
            }),
            cancellationToken: default,
            machinePolicyRegistryValues: TestMachinePolicy.Absent);

        Assert.True(app.Services.GetRequiredService<AuditForwarder>().Enabled);
        Assert.False(app.Services.GetRequiredService<LockedSettings>().IsLocked(Key));
    }
}
