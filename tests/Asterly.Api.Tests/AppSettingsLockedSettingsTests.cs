using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Asterly.Api.Data;
using Asterly.Api.Endpoints;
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
}
