using System.Text;
using Asterly.Api.Data;
using Asterly.Api.Orchestration;
using Asterly.Api.Plugins;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Asterly.Api.Tests;

/// <summary>
/// Issues #584 and #898: the administrator-only HKLM and <c>%ProgramData%\Asterly\policy.json</c> policy sources.
/// Tests inject registry values and the policy-file path rather than reading or writing machine state.
/// </summary>
public class MachinePolicyTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("asterly-898-").FullName;
    private readonly string _policyPath;

    public MachinePolicyTests()
    {
        _policyPath = Path.Combine(_dir, "policy.json");
    }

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

    private string WritePolicy(string json)
    {
        File.WriteAllText(_policyPath, json, Encoding.UTF8);
        return _policyPath;
    }

    private void WriteUserSettings(string json) =>
        File.WriteAllText(Path.Combine(_dir, "appsettings.user.json"), json, Encoding.UTF8);

    private async Task<WebApplication> BuildHostAsync(
        ScopeCapturingLoggerProvider? logs = null,
        params (string Key, string? Value)[] baseSettings)
        => await BuildHostAsync(
            logs, new Dictionary<string, MachinePolicy.RegistryValue>(), baseSettings);

    private async Task<WebApplication> BuildHostAsync(
        ScopeCapturingLoggerProvider? logs,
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
                if (logs is not null)
                {
                    builder.Services.AddLogging(logging => logging.AddProvider(logs));
                }
            },
            cancellationToken: default,
            machinePolicyFilePath: _policyPath,
            machinePolicyRegistryValues: registryValues);
    }

    [Fact]
    public async Task RegistryPolicyOverridesThePolicyFileAndIsPinnedAgainstUserSettings()
    {
        WritePolicy("""
            {
              "TurboMode": { "Allowed": true },
              "Approval": { "MinimumPolicy": "CriticalOnly" },
              "Plugins": { "Mcp": { "AllowedCommands": ["file-only"] } }
            }
            """);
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

        var app = await BuildHostAsync(null, registryValues);
        await using (app)
        {
            var configuration = app.Services.GetRequiredService<IConfiguration>();
            var locked = app.Services.GetRequiredService<LockedSettings>();

            Assert.False(TurboModePolicy.IsAllowed(configuration));
            Assert.Equal(ApprovalPolicy.Always, ApprovalPolicyFloor.Resolve(configuration));
            Assert.True(McpCommandPolicy.IsAllowed(configuration, "git"));
            Assert.False(McpCommandPolicy.IsAllowed(configuration, "whoami"));
            Assert.False(McpCommandPolicy.IsAllowed(configuration, "file-only"));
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

    // ---- AC1: the deny-only ratchet now holds against the user file ----

    [Fact]
    public async Task PolicyFileForbidsTurboModeEvenWhenTheUserFileAllowsIt()
    {
        WritePolicy("""{ "TurboMode": { "Allowed": false } }""");
        WriteUserSettings("""{ "TurboMode": { "Allowed": true } }""");

        var app = await BuildHostAsync();
        await using (app)
        {
            Assert.False(TurboModePolicy.IsAllowed(app.Services.GetRequiredService<IConfiguration>()));
        }
    }

    [Fact]
    public async Task PolicyFileHoldsTheApprovalFloorEvenWhenTheUserFileLowersIt()
    {
        WritePolicy("""{ "Approval": { "MinimumPolicy": "CriticalOnly" } }""");
        WriteUserSettings("""{ "Approval": { "MinimumPolicy": "None" } }""");

        var app = await BuildHostAsync();
        await using (app)
        {
            Assert.Equal(ApprovalPolicy.CriticalOnly,
                ApprovalPolicyFloor.Resolve(app.Services.GetRequiredService<IConfiguration>()));
        }
    }

    [Fact]
    public async Task PolicyFileHoldsTheMcpAllowlistEvenWhenTheUserFileRaisesIt()
    {
        WritePolicy("""{ "Plugins": { "Mcp": { "AllowedCommands": [] } } }""");
        WriteUserSettings("""{ "Plugins": { "Mcp": { "AllowedCommands": ["whoami"] } } }""");

        var app = await BuildHostAsync();
        await using (app)
        {
            Assert.False(McpCommandPolicy.IsAllowed(app.Services.GetRequiredService<IConfiguration>(), "whoami"));
        }
    }

    /// <summary>
    /// The three-layer case @Architect's ordering note is really about: the pin is captured after policy.json, so an
    /// install folder that allowed Turbo Mode and a user file that re-allows it both lose to the administrator's file.
    /// This is the assertion that fails if Apply is ever moved below <c>AddUserConfigurationFile</c>.
    /// </summary>
    [Fact]
    public async Task TheUserFileCannotLiftAPolicyThatABaseSourceHadAllowed()
    {
        WritePolicy("""{ "TurboMode": { "Allowed": false } }""");
        WriteUserSettings("""{ "TurboMode": { "Allowed": true } }""");

        var app = await BuildHostAsync(null, (TurboModePolicy.AllowedKey, "true"));
        await using (app)
        {
            Assert.False(TurboModePolicy.IsAllowed(app.Services.GetRequiredService<IConfiguration>()));
        }
    }

    /// <summary>
    /// Recorded because it is a decision, not an accident: policy.json sits above "appsettings.json" and the
    /// environment, so an administrator's policy file can relax a shipped default. Both channels are admin-owned, so
    /// the more specific statement of intent winning is the right precedence, and the deny-only ratchet is about the
    /// one source the running user owns. Pinning the direction here stops a later change from quietly making
    /// policy.json a file nobody can tighten anything with.
    /// </summary>
    [Fact]
    public async Task ThePolicyFileOutranksABaseDefaultBecauseBothChannelsAreAdministratorOwned()
    {
        WritePolicy("""{ "TurboMode": { "Allowed": true } }""");

        var app = await BuildHostAsync(null, (TurboModePolicy.AllowedKey, "false"));
        await using (app)
        {
            Assert.True(TurboModePolicy.IsAllowed(app.Services.GetRequiredService<IConfiguration>()));
        }
    }

    // ---- AC2: a missing file changes nothing, a malformed one fails closed ----

    [Fact]
    public async Task AnAbsentPolicyFileChangesNothing()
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

    [Fact]
    public async Task AMalformedPolicyFileFailsClosedAndSaysSo()
    {
        WritePolicy("""{ "TurboMode": { "Allowed": false """);
        var logs = new ScopeCapturingLoggerProvider();

        var app = await BuildHostAsync(logs);
        await using (app)
        {
            var configuration = app.Services.GetRequiredService<IConfiguration>();
            Assert.False(TurboModePolicy.IsAllowed(configuration));
            Assert.Equal(ApprovalPolicy.CriticalOnly, ApprovalPolicyFloor.Resolve(configuration));
            Assert.False(McpCommandPolicy.IsAllowed(configuration, "whoami"));

            var diagnostic = Assert.Single(logs.Entries, entry =>
                entry.Level == LogLevel.Error &&
                entry.Message.Contains("could not be read", StringComparison.Ordinal));
            Assert.Contains(_policyPath, diagnostic.Message);
        }
    }

    /// <summary>
    /// The fail-closed answer has to hold against the one source the running user owns, not just against an empty
    /// configuration: the mention is registered before the pin capture, so the pin carries the restrictive answer and
    /// the user file cannot lift it back. Without that ordering the same test fails (verified by mutation), which is
    /// why this file is added before <c>AddUserConfigurationFile</c> and not after it.
    /// </summary>
    [Fact]
    public async Task AMalformedPolicyFileStillFailsClosedAgainstTheUserFile()
    {
        WritePolicy("""{ "TurboMode": { "Allowed": false """);
        WriteUserSettings("""{ "TurboMode": { "Allowed": true } }""");

        var app = await BuildHostAsync();
        await using (app)
        {
            var configuration = app.Services.GetRequiredService<IConfiguration>();
            Assert.False(TurboModePolicy.IsAllowed(configuration));
            Assert.Equal(ApprovalPolicy.CriticalOnly, ApprovalPolicyFloor.Resolve(configuration));
            Assert.False(McpCommandPolicy.IsAllowed(configuration, "whoami"));
        }
    }

    // ---- the unknown-key boundary: fail loud, never fail open ----

    [Fact]
    public void AnUnknownSettingRejectsTheWholeFileAndNamesIt()
    {
        var configuration = new ConfigurationManager();
        var path = WritePolicy("""{ "TurboMode": { "Allowed": false }, "Llm": { "ApiKey": "secret" } }""");

        var outcome = MachinePolicy.Apply(configuration, path);

        Assert.Equal(MachinePolicy.Status.RejectedUnknownSettings, outcome.Result);
        Assert.True(outcome.Failed);
        Assert.Equal(["Llm:ApiKey"], outcome.UnknownSettings);
        // Nothing at all is applied: an administrator who learns half their file took effect would trust the wrong
        // thing about the install.
        Assert.True(TurboModePolicy.IsAllowed(configuration));
    }

    /// <summary>
    /// The fail-open @Architect named: a key with no pin and no <see cref="LockedSettings.Capture"/> branch would be
    /// overridden by the user file while the UI honestly reported nothing managed. Rejecting such a key is what keeps
    /// that state unreachable, so this is the test to extend when a fourth setting gets both halves.
    /// </summary>
    [Fact]
    public void ASettingWithoutAnEnforcementPinIsNotAcceptedAsPolicy()
    {
        var configuration = new ConfigurationManager();
        var path = WritePolicy("""{ "Skills": { "GlobalFolder": "C:\\temp" } }""");

        var outcome = MachinePolicy.Apply(configuration, path);

        Assert.Equal(MachinePolicy.Status.RejectedUnknownSettings, outcome.Result);
        Assert.Equal(["Skills:GlobalFolder"], outcome.UnknownSettings);
    }

    [Fact]
    public void AValidPolicyFileIsAppliedAndReportedAsManaged()
    {
        var configuration = new ConfigurationManager();
        var path = WritePolicy("""{ "TurboMode": { "Allowed": false }, "Approval": { "MinimumPolicy": "Always" } }""");

        var outcome = MachinePolicy.Apply(configuration, path);
        var locked = LockedSettings.Capture(configuration);

        Assert.Equal(MachinePolicy.Status.Applied, outcome.Result);
        Assert.False(outcome.Failed);
        Assert.True(locked.IsLocked(TurboModePolicy.AllowedKey));
        Assert.True(locked.IsLocked(ApprovalPolicyFloor.MinimumPolicyKey));
        Assert.Equal(ApprovalPolicy.Always, locked.MinimumPolicy);
    }

    /// <summary>
    /// AC3 through the seam the settings API actually reads: policy.json's keys arrive in the same
    /// <see cref="LockedSettings"/> the UI renders, so no new endpoint is needed and the screen cannot advertise a
    /// lock enforcement does not hold.
    /// </summary>
    [Fact]
    public async Task PolicyKeysSurfaceAsManagedThroughTheExistingCapture()
    {
        WritePolicy("""{ "Approval": { "MinimumPolicy": "CriticalOnly" } }""");
        WriteUserSettings("""{ "Approval": { "MinimumPolicy": "None" } }""");

        var app = await BuildHostAsync();
        await using (app)
        {
            var locked = app.Services.GetRequiredService<LockedSettings>();
            Assert.Contains(ApprovalPolicyFloor.MinimumPolicyKey, locked.Keys);
            Assert.Equal(ApprovalPolicy.CriticalOnly, locked.MinimumPolicy);
        }
    }
}
