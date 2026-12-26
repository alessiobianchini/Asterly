using Asterly.Api.Data;
using Asterly.Api.Orchestration;
using Asterly.Api.Plugins;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Asterly.Api.Tests;

/// <summary>
/// Issue #584: the administrator-only HKLM policy source. Tests inject registry values rather than reading or writing
/// machine state.
/// </summary>
public class MachinePolicyTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("asterly-584-").FullName;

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

    private void WriteUserSettings(string json) =>
        File.WriteAllText(Path.Combine(_dir, "appsettings.user.json"), json);

    private Task<WebApplication> BuildHostAsync(params (string Key, string? Value)[] baseSettings) =>
        BuildHostAsync(new Dictionary<string, MachinePolicy.RegistryValue>(), baseSettings);

    private async Task<WebApplication> BuildHostAsync(
        IReadOnlyDictionary<string, MachinePolicy.RegistryValue> registryValues,
        params (string Key, string? Value)[] baseSettings)
    {
        return await AsterlyHost.BuildWebApplicationAsync(
            [],
            builder =>
            {
                var settings = new Dictionary<string, string?>
                {
                    ["ConnectionStrings:DefaultConnection"] = $"Data Source={Path.Combine(_dir, "mafbot.db")}",
                    ["DataProtection:KeysPath"] = Path.Combine(_dir, "keys"),
                };
                foreach (var (key, value) in baseSettings)
                {
                    settings[key] = value;
                }

                builder.Configuration.AddInMemoryCollection(settings);
            },
            cancellationToken: default,
            machinePolicyRegistryValues: registryValues);
    }

    [Fact]
    public async Task RegistryPolicyIsPinnedAgainstUserSettings()
    {
        WriteUserSettings("""
            {
              "TurboMode": { "Allowed": true },
              "Approval": { "MinimumPolicy": "None" },
              "Plugins": { "Mcp": { "AllowedCommands": ["whoami"] } }
            }
            """);
        var registryValues = new Dictionary<string, MachinePolicy.RegistryValue>(StringComparer.OrdinalIgnoreCase)
        {
            [TurboModePolicy.AllowedKey] = new(MachinePolicy.RegistryValueType.DWord, 0),
            [ApprovalPolicyFloor.MinimumPolicyKey] = new(MachinePolicy.RegistryValueType.String, "Always"),
            [McpCommandPolicy.AllowedCommandsKey] = new(MachinePolicy.RegistryValueType.MultiString, new[] { "git" }),
        };

        var app = await BuildHostAsync(registryValues);
        await using (app)
        {
            var configuration = app.Services.GetRequiredService<IConfiguration>();
            var locked = app.Services.GetRequiredService<LockedSettings>();

            Assert.False(TurboModePolicy.IsAllowed(configuration));
            Assert.Equal(ApprovalPolicy.Always, ApprovalPolicyFloor.Resolve(configuration));
            Assert.True(McpCommandPolicy.IsAllowed(configuration, "git"));
            Assert.False(McpCommandPolicy.IsAllowed(configuration, "whoami"));
            Assert.True(locked.IsLocked(TurboModePolicy.AllowedKey));
            Assert.True(locked.IsLocked(ApprovalPolicyFloor.MinimumPolicyKey));
            Assert.True(locked.IsLocked(McpCommandPolicy.AllowedCommandsKey));
        }
    }

    [Fact]
    public void UnknownRegistrySettingFailsClosedWithoutApplyingAnyRegistryValues()
    {
        var configuration = new ConfigurationManager();
        configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            [TurboModePolicy.AllowedKey] = "true",
            [ApprovalPolicyFloor.MinimumPolicyKey] = "None",
            [McpCommandPolicy.AllowedCommandsKey] = "git",
            [$"{McpCommandPolicy.AllowedCommandsKey}:0"] = "git",
        });
        var values = new Dictionary<string, MachinePolicy.RegistryValue>(StringComparer.OrdinalIgnoreCase)
        {
            [TurboModePolicy.AllowedKey] = new(MachinePolicy.RegistryValueType.DWord, 1),
            ["Llm:ApiKey"] = new(MachinePolicy.RegistryValueType.String, "not-logged"),
        };

        var outcome = MachinePolicy.ApplyRegistry(configuration, values);

        Assert.Equal(MachinePolicy.RegistryStatus.RejectedUnknownSettings, outcome.Result);
        Assert.Equal(["Llm:ApiKey"], outcome.UnknownSettings);
        Assert.False(TurboModePolicy.IsAllowed(configuration));
        Assert.Equal(ApprovalPolicy.CriticalOnly, ApprovalPolicyFloor.Resolve(configuration));
        Assert.False(McpCommandPolicy.IsAllowed(configuration, "git"));
    }

    [Theory]
    [InlineData((int)MachinePolicy.RegistryValueType.String, "true")]
    [InlineData((int)MachinePolicy.RegistryValueType.DWord, 2)]
    public void InvalidRegistryTurboValueFailsClosed(int kind, object value)
    {
        var configuration = new ConfigurationManager();
        var values = new Dictionary<string, MachinePolicy.RegistryValue>(StringComparer.OrdinalIgnoreCase)
        {
            [TurboModePolicy.AllowedKey] = new((MachinePolicy.RegistryValueType)kind, value),
        };

        var outcome = MachinePolicy.ApplyRegistry(configuration, values);

        Assert.Equal(MachinePolicy.RegistryStatus.Malformed, outcome.Result);
        Assert.Equal([TurboModePolicy.AllowedKey], outcome.InvalidSettings);
        Assert.False(TurboModePolicy.IsAllowed(configuration));
        Assert.Equal(ApprovalPolicy.CriticalOnly, ApprovalPolicyFloor.Resolve(configuration));
        Assert.False(McpCommandPolicy.IsAllowed(configuration, "git"));
    }

    [Fact]
    public void EmptyRegistryMcpAllowlistIsAnExplicitDenyAllPolicy()
    {
        var configuration = new ConfigurationManager();
        var values = new Dictionary<string, MachinePolicy.RegistryValue>(StringComparer.OrdinalIgnoreCase)
        {
            [McpCommandPolicy.AllowedCommandsKey] = new(MachinePolicy.RegistryValueType.MultiString, Array.Empty<string>()),
        };

        var outcome = MachinePolicy.ApplyRegistry(configuration, values);

        Assert.Equal(MachinePolicy.RegistryStatus.Applied, outcome.Result);
        Assert.True(McpCommandPolicy.IsConfigured(configuration));
        Assert.False(McpCommandPolicy.IsAllowed(configuration, "git"));
    }

    [Fact]
    public void APaddedRegistryCommandIsEnforcedAndPublishedTrimmed()
    {
        // IsAllowed compares the command's first token against the snapshot without trimming it, and the file reader
        // trims every entry; an untrimmed registry value therefore advertised "npx" in the settings UI while refusing
        // it at save time (#930). Snapshot and configuration array must be the same answer.
        var configuration = new ConfigurationManager();
        var values = new Dictionary<string, MachinePolicy.RegistryValue>(StringComparer.OrdinalIgnoreCase)
        {
            [McpCommandPolicy.AllowedCommandsKey] = new(MachinePolicy.RegistryValueType.MultiString, new[] { " npx " }),
        };

        var outcome = MachinePolicy.ApplyRegistry(configuration, values);

        Assert.Equal(MachinePolicy.RegistryStatus.Applied, outcome.Result);
        Assert.True(McpCommandPolicy.IsAllowed(configuration, "npx @acme/server"));
        Assert.Equal(["npx"], McpCommandPolicy.ResolveAllowed(configuration)!);
        Assert.Equal(["npx"], configuration.GetSection(McpCommandPolicy.AllowedCommandsKey).Get<string[]>()!);
    }

    [Fact]
    public async Task AnAbsentRegistryPolicyChangesNothing()
    {
        var app = await BuildHostAsync();
        await using (app)
        {
            var configuration = app.Services.GetRequiredService<IConfiguration>();
            Assert.True(TurboModePolicy.IsAllowed(configuration));
            Assert.Equal(ApprovalPolicy.None, ApprovalPolicyFloor.Resolve(configuration));
            Assert.Empty(app.Services.GetRequiredService<LockedSettings>().Keys);
        }
    }
}
