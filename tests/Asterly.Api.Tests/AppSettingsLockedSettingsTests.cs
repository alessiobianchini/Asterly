using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Asterly.Api.Data;
using Asterly.Api.Endpoints;
using Asterly.Api.Orchestration;
using Asterly.Api.Plugins;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Asterly.Api.Tests;

/// <summary>
/// Issue 881: the app-settings contract has to tell the UI which settings are not the user's to change, so #830 can
/// render them as managed. The rule this file defends is that "locked" means "pinned against the user file", never
/// "some source mentions it": a floor that only appsettings.user.json mentions is the user's own choice, and labelling
/// it managed would show a lock the user can lift by editing the file again.
/// </summary>
public class AppSettingsLockedSettingsTests
{
    private const string MinimumPolicyKey = "Approval:MinimumPolicy";
    private const string TurboModeAllowedKey = "TurboMode:Allowed";
    private const string McpAllowedCommandsKey = "Plugins:Mcp:AllowedCommands";

    private static WebApplicationFactory<Program> Factory(params (string Key, string? Value)[] settings)
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"asterly-881-{Guid.NewGuid():N}.db");
        return new WebApplicationFactory<Program>().WithWebHostBuilder(host =>
        {
            host.UseSetting("ConnectionStrings:DefaultConnection", $"Data Source={dbPath}");
            host.UseSetting("DataProtection:KeysPath", Path.Combine(Path.GetTempPath(), $"asterly-881-keys-{Guid.NewGuid():N}"));
            foreach (var (key, value) in settings)
            {
                host.UseSetting(key, value);
            }
        });
    }

    private static async Task<JsonElement> ReadAsync(WebApplicationFactory<Program> factory)
    {
        using var client = factory.CreateAuthenticatedClient();
        return await client.GetFromJsonAsync<JsonElement>("/api/app-settings");
    }

    private static string[] LockedKeysOf(JsonElement settings) =>
        [.. settings.GetProperty("lockedKeys").EnumerateArray().Select(e => e.GetString()!)];

    // ---- an install nobody restricted still answers with both fields ----

    [Fact]
    public async Task AnUnrestrictedInstallReportsNothingLockedAndNoFloor()
    {
        using var factory = Factory();
        var settings = await ReadAsync(factory);

        // "Never an absent field": the empty array is itself the answer, so #830 needs no null branch.
        Assert.Equal(JsonValueKind.Array, settings.GetProperty("lockedKeys").ValueKind);
        Assert.Empty(LockedKeysOf(settings));
        Assert.Equal(JsonValueKind.Null, settings.GetProperty("approvalEffectiveMinimumPolicy").ValueKind);
    }

    // ---- a pinned floor is locked, with the effective minimum beside it ----

    [Fact]
    public async Task AFloorSetByTheAdministratorLocksItsKeyAndReportsTheEffectiveMinimum()
    {
        using var factory = Factory((MinimumPolicyKey, "Always"));
        var settings = await ReadAsync(factory);

        Assert.Contains(MinimumPolicyKey, LockedKeysOf(settings));
        // By name, because AsterlyHost.cs:202-203 registers JsonStringEnumConverter for responses.
        Assert.Equal(nameof(ApprovalPolicy.Always), settings.GetProperty("approvalEffectiveMinimumPolicy").GetString());
    }

    [Fact]
    public async Task AFloorThatWasMentionedButCannotBeReadStillReportsALockedKey()
    {
        using var factory = Factory((MinimumPolicyKey, "nonsense"));
        var settings = await ReadAsync(factory);

        // ApprovalPolicyFloor fails closed here (#852), so the contract has to agree with it: a read the server could
        // not resolve must never reach the UI as "unlocked".
        Assert.Contains(MinimumPolicyKey, LockedKeysOf(settings));
        Assert.Equal(nameof(ApprovalPolicy.CriticalOnly), settings.GetProperty("approvalEffectiveMinimumPolicy").GetString());
    }

    [Fact]
    public async Task AnExplicitFloorOfNoneIsNotALockBecauseNothingIsRestricted()
    {
        using var factory = Factory((MinimumPolicyKey, "None"));
        var settings = await ReadAsync(factory);

        // The floor pin is restrict-only (AsterlyHost.cs:678-687), so "None" creates no lock; reporting one would put
        // a "managed" pill over a setting that restricts nothing.
        Assert.DoesNotContain(MinimumPolicyKey, LockedKeysOf(settings));
        Assert.Equal(JsonValueKind.Null, settings.GetProperty("approvalEffectiveMinimumPolicy").ValueKind);
    }

    [Fact]
    public async Task TheOtherAdministratorPoliciesReportTheirOwnKeys()
    {
        using var factory = Factory((TurboModeAllowedKey, "false"), (McpAllowedCommandsKey + ":0", "git"));
        var settings = await ReadAsync(factory);

        var locked = LockedKeysOf(settings);
        Assert.Contains(TurboModeAllowedKey, locked);
        Assert.Contains(McpAllowedCommandsKey, locked);
    }

    [Fact]
    public async Task AllowingTurboModeExplicitlyIsNotALockBecauseTheUserMayStillTurnItOff()
    {
        using var factory = Factory((TurboModeAllowedKey, "true"));
        var settings = await ReadAsync(factory);

        Assert.DoesNotContain(TurboModeAllowedKey, LockedKeysOf(settings));
    }

    // ---- a key the user file alone mentions must not be reported as locked ----

    // The same composition startup performs, as in ApprovalPolicyFloorTests.cs:342-381: a source added through
    // configureBuilder sits before the user file, which AddUserConfigurationFile layers last (AsterlyHost.cs:48).
    private static async Task<AppSettingsDto> ReadWithUserFileAsync(string? adminFloor, string userFileJson)
    {
        var dir = Directory.CreateTempSubdirectory("asterly-881-userfile-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(dir, "appsettings.user.json"), userFileJson);
            var app = await AsterlyHost.BuildWebApplicationAsync(
                [],
                builder =>
                {
                    var settings = new Dictionary<string, string?>
                    {
                        ["ConnectionStrings:DefaultConnection"] = $"Data Source={Path.Combine(dir, "asterly-881.db")}",
                        ["DataProtection:KeysPath"] = Path.Combine(dir, "keys"),
                    };
                    if (adminFloor is not null)
                    {
                        settings[MinimumPolicyKey] = adminFloor;
                    }

                    builder.Configuration.AddInMemoryCollection(settings);
                },
                cancellationToken: default,
                machinePolicyRegistryValues: TestMachinePolicy.Absent);
            try
            {
                return await AppSettingsApi.ReadAsync(app.Services, CancellationToken.None);
            }
            finally
            {
                await app.DisposeAsync();
            }
        }
        finally
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    [Fact]
    public async Task AKeyTheUserFileAloneMentionsIsNotReportedAsLocked()
    {
        var settings = await ReadWithUserFileAsync(adminFloor: null,
            """{ "Approval": { "MinimumPolicy": "Always" }, "Transfer": { "Note": "from-user" } }""");

        // The user restricted themselves: a choice, not a lock, so it must not render as managed.
        Assert.DoesNotContain(MinimumPolicyKey, settings.LockedKeys);
    }

    [Fact]
    public async Task AKeyPinnedAgainstAUserLiftIsStillLockedAndReportsThePinnedValue()
    {
        var settings = await ReadWithUserFileAsync(adminFloor: "Always",
            """{ "Approval": { "MinimumPolicy": "None" }, "Transfer": { "Note": "from-user" } }""");

        // The pin makes the lift fail at runtime, so the contract has to say the same thing the enforcement does -
        // the display-vs-run lesson from #679.
        Assert.Contains(MinimumPolicyKey, settings.LockedKeys);
        Assert.Equal(ApprovalPolicy.Always, settings.ApprovalEffectiveMinimumPolicy);
    }

    // ---- the shape stays compatible ----

    [Fact]
    public async Task TheContractKeepsTheLegacyFieldsAtTheSamePositions()
    {
        using var factory = Factory((MinimumPolicyKey, "Always"));
        using var client = factory.CreateAuthenticatedClient();
        var raw = await client.GetStringAsync("/api/app-settings");

        var keepAwake = raw.IndexOf("\"keepAwakeEnabled\"", StringComparison.Ordinal);
        var automation = raw.IndexOf("\"automationEnabled\"", StringComparison.Ordinal);
        var locked = raw.IndexOf("\"lockedKeys\"", StringComparison.Ordinal);
        var floor = raw.IndexOf("\"approvalEffectiveMinimumPolicy\"", StringComparison.Ordinal);

        Assert.True(keepAwake >= 0 && automation > keepAwake, $"legacy fields reordered: {raw}");
        Assert.True(locked > automation && floor > locked, $"new fields must follow the legacy ones: {raw}");
    }

    [Fact]
    public async Task ThePutResponseCarriesTheSameLockedFields()
    {
        using var factory = Factory((MinimumPolicyKey, "Always"));
        using var client = factory.CreateAuthenticatedClient();

        var response = await client.PutAsJsonAsync("/api/app-settings", new { keepAwakeEnabled = true });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var settings = await response.Content.ReadFromJsonAsync<JsonElement>();

        Assert.Contains(MinimumPolicyKey, LockedKeysOf(settings));
        Assert.Equal(nameof(ApprovalPolicy.Always), settings.GetProperty("approvalEffectiveMinimumPolicy").GetString());
    }

    // A consumer written before #881 (the desktop tray, TrayApplicationContext.cs:269-270) must still compile and get
    // an honest empty answer rather than a null list it would have to guard.
    [Fact]
    public async Task ReadAsyncReturnsAnEmptyListRatherThanNullForOldConsumers()
    {
        using var factory = Factory();
        var dto = await AppSettingsApi.ReadAsync(factory.Services, CancellationToken.None);

        Assert.NotNull(dto.LockedKeys);
        Assert.Empty(dto.LockedKeys);
        Assert.Null(dto.ApprovalEffectiveMinimumPolicy);
    }

    // ---- #930: the allowlist the plugin editor has to warn about is the one the server enforces ----

    private static string[]? McpCommandsOf(JsonElement settings) =>
        settings.GetProperty("mcpAllowedCommands").ValueKind == JsonValueKind.Null
            ? null
            : [.. settings.GetProperty("mcpAllowedCommands").EnumerateArray().Select(e => e.GetString()!)];

    private static bool EgressRestrictedOf(JsonElement settings) =>
        settings.GetProperty("mcpEgressRestricted").GetBoolean();

    // ---- #942: the sentence in the plugin editor is only honest if the flag beside it is the enforcement answer ----

    [Fact]
    public async Task AnUnlockedInstallPublishesTheEgressRuleAsOff()
    {
        // The whole non-breaking claim of #942: an install nobody restricted must not start advertising an address
        // rule, because #941's copy tells users a URL is always a valid answer and on this install that is true.
        using var factory = Factory();
        var settings = await ReadAsync(factory);

        Assert.False(EgressRestrictedOf(settings));
    }

    [Fact]
    public async Task ALockedAllowlistPublishesTheEgressRuleAsOn()
    {
        using var factory = Factory((McpAllowedCommandsKey + ":0", "npx"));
        var settings = await ReadAsync(factory);
        var configuration = factory.Services.GetRequiredService<IConfiguration>();

        Assert.True(EgressRestrictedOf(settings));
        // The flag and the decision are the same answer: an editor that says "private addresses are refused" has to
        // be standing where the save endpoint really refuses them.
        Assert.False(McpCommandPolicy.IsAllowed(configuration, "http://localhost:9000/mcp"));
    }

    [Fact]
    public async Task TheAdministratorOptOutTurnsThePublishedEgressFlagOff()
    {
        // Relaxing only the address rule must relax the copy too, or the editor refuses a save the server accepts -
        // the drift #930 removed, moved from the command list into the egress flag.
        using var factory = Factory(
            (McpAllowedCommandsKey + ":0", "npx"),
            ("Plugins:Mcp:AllowPrivateUrlEndpoints", "true"));
        var settings = await ReadAsync(factory);
        var configuration = factory.Services.GetRequiredService<IConfiguration>();

        Assert.False(EgressRestrictedOf(settings));
        Assert.True(McpCommandPolicy.IsAllowed(configuration, "http://localhost:9000/mcp"));
        // The command rule is untouched by the opt-out.
        Assert.False(McpCommandPolicy.IsAllowed(configuration, "powershell"));
    }

    [Fact]
    public async Task AnUnreadableOptOutPublishesTheRuleAsOnBecauseItFailsClosed()
    {
        using var factory = Factory(
            (McpAllowedCommandsKey + ":0", "npx"),
            ("Plugins:Mcp:AllowPrivateUrlEndpoints", "yes-please"));
        var settings = await ReadAsync(factory);

        Assert.True(EgressRestrictedOf(settings));
    }

    [Fact]
    public async Task ALockedEmptyAllowlistStillPublishesTheEgressRuleAsOn()
    {
        // `[]` means "no command may run", which is exactly the install whose only way to add a server is a URL -
        // so its copy must name the address bound rather than promise any URL works.
        using var factory = Factory((McpAllowedCommandsKey, string.Empty));
        var settings = await ReadAsync(factory);

        Assert.True(EgressRestrictedOf(settings));
        Assert.Empty(McpCommandsOf(settings)!);
    }

    [Fact]
    public async Task AnUnlockedAllowlistPublishesNoCommandListSoTheEditorStaysQuiet()
    {
        using var factory = Factory();
        var settings = await ReadAsync(factory);

        Assert.DoesNotContain(McpAllowedCommandsKey, LockedKeysOf(settings));
        // Null, not an empty array: the empty array would read as "nothing may run", which is the opposite answer.
        Assert.Equal(JsonValueKind.Null, settings.GetProperty("mcpAllowedCommands").ValueKind);
        Assert.Null(McpCommandsOf(settings));
    }

    [Fact]
    public async Task ALockedAllowlistPublishesTheSameCommandsTheSaveEndpointAccepts()
    {
        using var factory = Factory((McpAllowedCommandsKey + ":0", "npx"), (McpAllowedCommandsKey + ":1", "git"));
        var settings = await ReadAsync(factory);

        Assert.Contains(McpAllowedCommandsKey, LockedKeysOf(settings));
        Assert.Equal(["npx", "git"], McpCommandsOf(settings)!);
    }

    [Fact]
    public async Task ALockedEmptyAllowlistPublishesAnEmptyListRatherThanNull()
    {
        // Mentioned with no entries: McpCommandPolicy.IsAllowed then refuses every stdio command, so the UI must see
        // "restricts everything" rather than the "no policy at all" answer a null would be misread as.
        using var factory = Factory((McpAllowedCommandsKey, string.Empty));
        var settings = await ReadAsync(factory);

        Assert.Contains(McpAllowedCommandsKey, LockedKeysOf(settings));
        Assert.Equal(JsonValueKind.Array, settings.GetProperty("mcpAllowedCommands").ValueKind);
        Assert.Empty(McpCommandsOf(settings)!);
    }

    [Fact]
    public async Task ALockedAllowlistPublishesThePinnedSnapshotTheEnforcementComparesAgainst()
    {
        // IsAllowed compares against the snapshot when the host pinned one, so publishing the live key here would let
        // the editor advertise a command the save endpoint refuses. This pins the contract to the enforcement's source.
        using var factory = Factory(
            (McpAllowedCommandsKey + ":0", "npx"),
            ("Plugins:Mcp:InternalAllowedCommandsSnapshot", """["dotnet"]"""));
        var settings = await ReadAsync(factory);

        Assert.Contains(McpAllowedCommandsKey, LockedKeysOf(settings));
        Assert.Equal(["dotnet"], McpCommandsOf(settings)!);
    }

    [Fact]
    public async Task ARegistryAllowlistIsPublishedAndEnforcedAfterAUserLift()
    {
        // The reachable shape where the two sources disagree: the registry mentions the key with a null value and pins
        // the snapshot (MachinePolicy.cs:155-166), then the user file rewrites the live list on top of it. The published
        // list and the runtime check must both answer with the pinned one, or the editor advertises a command the save
        // endpoint refuses - #930's bug reintroduced. Resolving the list only inside the IsLocked branch is what would
        // let that drift back in.
        var dir = Directory.CreateTempSubdirectory("asterly-930-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(dir, "appsettings.user.json"),
                """{ "Plugins": { "Mcp": { "AllowedCommands": ["whoami"] } } }""");
            var registryValues = new Dictionary<string, MachinePolicy.RegistryValue>(StringComparer.OrdinalIgnoreCase)
            {
                [McpAllowedCommandsKey] = new(MachinePolicy.RegistryValueType.MultiString, new[] { "git" }),
            };
            var app = await AsterlyHost.BuildWebApplicationAsync(
                [],
                builder => builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:DefaultConnection"] = $"Data Source={Path.Combine(dir, "asterly-930.db")}",
                    ["DataProtection:KeysPath"] = Path.Combine(dir, "keys"),
                }),
                cancellationToken: default,
                machinePolicyRegistryValues: registryValues);
            await using (app)
            {
                var dto = await AppSettingsApi.ReadAsync(app.Services, CancellationToken.None);

                Assert.Contains(McpAllowedCommandsKey, dto.LockedKeys);
                Assert.Equal(["git"], dto.McpAllowedCommands);
                var configuration = app.Services.GetRequiredService<IConfiguration>();
                Assert.True(McpCommandPolicy.IsAllowed(configuration, "git commit"));
                Assert.False(McpCommandPolicy.IsAllowed(configuration, "whoami"));
            }
        }
        finally
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    [Fact]
    public async Task AnInstallWithNeitherSourcePublishesNoListRatherThanAnEmptyOne()
    {
        // Distinct from the locked-empty answer above: no snapshot and no live key must stay "restricts nothing".
        using var factory = Factory(("Plugins:Mcp:InternalAllowedCommandsSnapshot", "null"));
        var settings = await ReadAsync(factory);

        Assert.Equal(JsonValueKind.Null, settings.GetProperty("mcpAllowedCommands").ValueKind);
        Assert.True(McpCommandPolicy.IsAllowed(factory.Services.GetRequiredService<IConfiguration>(), "anything"));
    }

    [Fact]
    public async Task AGPOOptOutIsHonouredAfterTheUserFileAndSurvivesALiftAttempt()
    {
        // The reason the opt-out is in MachinePolicy.AllowedKeys at all: an enterprise admin who sets it by GPO would
        // otherwise have the whole registry source rejected (RejectedUnknownSettings -> FailClosed) and silently lose
        // their allowlist too. This is the shape that would be a footgun, so it is pinned rather than reasoned about.
        var dir = Directory.CreateTempSubdirectory("asterly-942-optout-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(dir, "appsettings.user.json"),
                """{ "Plugins": { "Mcp": { "AllowedCommands": ["whoami"] } } }""");
            var registryValues = new Dictionary<string, MachinePolicy.RegistryValue>(StringComparer.OrdinalIgnoreCase)
            {
                [McpAllowedCommandsKey] = new(MachinePolicy.RegistryValueType.MultiString, new[] { "git" }),
                ["Plugins:Mcp:AllowPrivateUrlEndpoints"] = new(MachinePolicy.RegistryValueType.DWord, 1),
            };
            var app = await AsterlyHost.BuildWebApplicationAsync(
                [],
                builder => builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:DefaultConnection"] = $"Data Source={Path.Combine(dir, "asterly-942.db")}",
                    ["DataProtection:KeysPath"] = Path.Combine(dir, "keys"),
                }),
                cancellationToken: default,
                machinePolicyRegistryValues: registryValues);
            await using (app)
            {
                var dto = await AppSettingsApi.ReadAsync(app.Services, CancellationToken.None);

                Assert.Equal(["git"], dto.McpAllowedCommands);
                Assert.False(dto.McpEgressRestricted);
                var configuration = app.Services.GetRequiredService<IConfiguration>();
                Assert.True(McpCommandPolicy.IsAllowed(configuration, "http://localhost:9000/mcp"));
                Assert.False(McpCommandPolicy.IsAllowed(configuration, "whoami"));
            }
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task AGPOCloseOfTheGateStaysClosedAgainstTheUserFile()
    {
        // The mirror case: an administrator who sets 0 by GPO must not be lifted by the file beside the database that
        // the local user owns (#691). Without the snapshot this is the exact shape that reads as a silent fail-open.
        var dir = Directory.CreateTempSubdirectory("asterly-942-lift-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(dir, "appsettings.user.json"),
                """{ "Plugins": { "Mcp": { "AllowPrivateUrlEndpoints": true } } }""");
            var registryValues = new Dictionary<string, MachinePolicy.RegistryValue>(StringComparer.OrdinalIgnoreCase)
            {
                [McpAllowedCommandsKey] = new(MachinePolicy.RegistryValueType.MultiString, new[] { "git" }),
                ["Plugins:Mcp:AllowPrivateUrlEndpoints"] = new(MachinePolicy.RegistryValueType.DWord, 0),
            };
            var app = await AsterlyHost.BuildWebApplicationAsync(
                [],
                builder => builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:DefaultConnection"] = $"Data Source={Path.Combine(dir, "asterly-942.db")}",
                    ["DataProtection:KeysPath"] = Path.Combine(dir, "keys"),
                }),
                cancellationToken: default,
                machinePolicyRegistryValues: registryValues);
            await using (app)
            {
                var dto = await AppSettingsApi.ReadAsync(app.Services, CancellationToken.None);

                Assert.True(dto.McpEgressRestricted);
                Assert.False(McpCommandPolicy.IsAllowed(
                    app.Services.GetRequiredService<IConfiguration>(), "http://localhost:9000/mcp"));
            }
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task AMalformedRegistryOptOutFailsTheWholeRegistrySourceClosed()
    {
        // RegistryValueType.String is the wrong kind for this key. Silently skipping it would leave the admin
        // believing they opened a gate that is still shut, so it keeps #584's rule: one malformed value voids every
        // registry value, which lands on deny-all rather than on the allowlist the admin also wrote.
        var dir = Directory.CreateTempSubdirectory("asterly-942-bad-").FullName;
        try
        {
            var registryValues = new Dictionary<string, MachinePolicy.RegistryValue>(StringComparer.OrdinalIgnoreCase)
            {
                [McpAllowedCommandsKey] = new(MachinePolicy.RegistryValueType.MultiString, new[] { "git" }),
                ["Plugins:Mcp:AllowPrivateUrlEndpoints"] = new(MachinePolicy.RegistryValueType.String, "true"),
            };
            var app = await AsterlyHost.BuildWebApplicationAsync(
                [],
                builder => builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:DefaultConnection"] = $"Data Source={Path.Combine(dir, "asterly-942.db")}",
                    ["DataProtection:KeysPath"] = Path.Combine(dir, "keys"),
                    [McpAllowedCommandsKey + ":0"] = "npx",
                }),
                cancellationToken: default,
                machinePolicyRegistryValues: registryValues);
            await using (app)
            {
                var dto = await AppSettingsApi.ReadAsync(app.Services, CancellationToken.None);

                Assert.Empty(dto.McpAllowedCommands!);
                Assert.True(dto.McpEgressRestricted);
                // Deny-all is the locked shape: no command and no URL, and the editor has to say so.
                Assert.False(McpCommandPolicy.IsAllowed(
                    app.Services.GetRequiredService<IConfiguration>(), "git"));
                Assert.False(McpCommandPolicy.IsAllowed(
                    app.Services.GetRequiredService<IConfiguration>(), "http://localhost:9000/mcp"));
            }
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task TheContractKeepsTheNewFieldAfterTheExistingOnes()
    {
        using var factory = Factory((McpAllowedCommandsKey + ":0", "npx"));
        using var client = factory.CreateAuthenticatedClient();
        var raw = await client.GetStringAsync("/api/app-settings");

        var locked = raw.IndexOf("\"lockedKeys\"", StringComparison.Ordinal);
        var floor = raw.IndexOf("\"approvalEffectiveMinimumPolicy\"", StringComparison.Ordinal);
        var commands = raw.IndexOf("\"mcpAllowedCommands\"", StringComparison.Ordinal);

        Assert.True(floor > locked && commands > floor, $"new fields must follow the legacy ones: {raw}");
    }
}
