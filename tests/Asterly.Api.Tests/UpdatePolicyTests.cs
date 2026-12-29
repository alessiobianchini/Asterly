using Asterly.Api.Orchestration;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Asterly.Api.Tests;

/// <summary>
/// Issue 1004: <c>Updates:Enabled</c> (REG_DWORD). 0 stops the update check; the desktop process reads the machine
/// policy itself, so neither the user file nor a missing host can turn the check back on.
/// </summary>
public sealed class UpdatePolicyTests : IDisposable
{
    // Literal on purpose: ManagedSettingsKeyDriftTests pins the string against the code and the web mirror.
    private const string Key = "Updates:Enabled";

    private readonly string _dir = Directory.CreateTempSubdirectory("asterly-1004-updates-").FullName;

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
    public void NoPolicyLeavesUpdatesAlone()
    {
        Assert.False(UpdatePolicy.IsDisabledByMachinePolicy(Registry()));
        Assert.False(UpdatePolicy.IsDisabled(new ConfigurationBuilder().Build()));
    }

    [Fact]
    public void ZeroDisablesTheUpdateCheck()
    {
        Assert.True(UpdatePolicy.IsDisabledByMachinePolicy(Registry((Key, DWord(0)))));
    }

    [Fact]
    public void OneIsAcceptedAndChangesNothing()
    {
        var configuration = new ConfigurationManager();

        var outcome = MachinePolicy.ApplyRegistry(configuration, Registry((Key, DWord(1))));

        Assert.Equal(MachinePolicy.RegistryStatus.Applied, outcome.Result);
        Assert.False(UpdatePolicy.IsDisabled(configuration));
        Assert.False(LockedSettings.Capture(configuration).IsLocked(Key));
    }

    [Theory]
    [InlineData((int)MachinePolicy.RegistryValueType.DWord, 2)]
    [InlineData((int)MachinePolicy.RegistryValueType.DWord, -1)]
    [InlineData((int)MachinePolicy.RegistryValueType.String, "0")]
    [InlineData((int)MachinePolicy.RegistryValueType.MultiString, null)]
    public void AMalformedValueFailsClosedWhichMeansNoUpdateCheck(int kind, object? value)
    {
        var values = Registry((Key, new((MachinePolicy.RegistryValueType)kind, value)));
        var configuration = new ConfigurationManager();

        var outcome = MachinePolicy.ApplyRegistry(configuration, values);

        Assert.Equal(MachinePolicy.RegistryStatus.Malformed, outcome.Result);
        Assert.Equal([Key], outcome.InvalidSettings);
        Assert.True(UpdatePolicy.IsDisabled(configuration));
        Assert.True(UpdatePolicy.IsDisabledByMachinePolicy(values));
    }

    [Fact]
    public void AnUnrelatedRejectedValueAlsoClosesTheUpdateCheck()
    {
        var values = Registry(("Llm:ApiKey", new(MachinePolicy.RegistryValueType.String, "x")), (Key, DWord(1)));

        Assert.True(UpdatePolicy.IsDisabledByMachinePolicy(values));
        Assert.True(UpdatePolicy.IsDisabledByMachinePolicy(Registry((TurboModePolicy.AllowedKey, DWord(5)))));
    }

    [Fact]
    public async Task UserFileCannotTurnUpdatesBackOnAndTheKeyReportsAsManaged()
    {
        File.WriteAllText(
            Path.Combine(_dir, "appsettings.user.json"),
            """{"Updates":{"Enabled":true,"InternalDisabledByPolicySnapshot":"false"}}""");

        await using var app = await AsterlyHost.BuildWebApplicationAsync(
            [],
            builder => builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = $"Data Source={Path.Combine(_dir, "mafbot.db")}",
                ["DataProtection:KeysPath"] = Path.Combine(_dir, "keys"),
            }),
            cancellationToken: default,
            machinePolicyRegistryValues: Registry((Key, DWord(0))));

        var configuration = app.Services.GetRequiredService<IConfiguration>();
        Assert.True(UpdatePolicy.IsDisabled(configuration));
        Assert.True(app.Services.GetRequiredService<LockedSettings>().IsLocked(Key));
    }
}
