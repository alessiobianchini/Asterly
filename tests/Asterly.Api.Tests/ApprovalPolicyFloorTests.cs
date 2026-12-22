using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Asterly.Api;
using Asterly.Api.Data;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Asterly.Api.Tests;

/// <summary>
/// Red tests for issue 829 (test-first per room rule 9; @Developer owns the implementation on this branch).
/// AC1: both bot write paths - POST /api/bots (BotsEndpoints.cs:75 defaults only when the field is null) and
/// PUT /api/bots/{id} (BotsEndpoints.cs:137-140 assigns request.ApprovalPolicy.Value unclamped) - must refuse a
/// policy below an administrator's floor and name the configuration key. AC1b: the settings-import path
/// (SettingsTransferEndpoints.cs:341) is the third write path and must not plant a below-floor row - that is the
/// hole that made #584's first version incomplete. AC2: a bot stored as None before the floor existed must run and
/// read as at least the floor while the stored value stays untouched, the split GroupChatOrchestrator.cs:162-165
/// applies to Turbo Mode. AC3: the floor is a configuration channel, so appsettings.user.json - user-writable and
/// read last (AsterlyHost.cs:649-650) - must not be able to lift it.
/// No new type or member is referenced on purpose, so the suite compiles and these fail on behaviour rather than
/// on a missing symbol (the #584 false-red).
/// </summary>
public class ApprovalPolicyFloorTests
{
    // The key agreed on issue 829; literal here on purpose - renaming it is a design change, not a refactor.
    private const string MinimumPolicyKey = "Approval:MinimumPolicy";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private static WebApplicationFactory<Program> Factory(params (string Key, string Value)[] settings)
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"asterly-829-approval-floor-{Guid.NewGuid():N}.db");
        return new WebApplicationFactory<Program>().WithWebHostBuilder(host =>
        {
            host.UseSetting("ConnectionStrings:DefaultConnection", $"Data Source={dbPath}");
            host.UseSetting("DataProtection:KeysPath", Path.Combine(Path.GetTempPath(), $"asterly-829-keys-{Guid.NewGuid():N}"));
            foreach (var (key, value) in settings)
            {
                host.UseSetting(key, value);
            }
        });
    }

    private static async Task<BotDefinition> SeedBotAsync(
        WebApplicationFactory<Program> factory, string name, ApprovalPolicy policy)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
        var bot = new BotDefinition
        {
            Id = Guid.NewGuid(),
            Name = name,
            RoleDescription = "r",
            SystemPrompt = "s",
            ApprovalPolicy = policy,
        };
        db.Bots.Add(bot);
        await db.SaveChangesAsync();
        return bot;
    }

    private static async Task<ApprovalPolicy> StoredPolicyAsync(
        WebApplicationFactory<Program> factory, Guid botId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
        return await db.Bots.AsNoTracking().Where(b => b.Id == botId).Select(b => b.ApprovalPolicy).FirstAsync();
    }

    private static async Task<bool> HasBotAsync(WebApplicationFactory<Program> factory, string name)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
        return await db.Bots.AsNoTracking().AnyAsync(b => b.Name == name);
    }

    // ---- AC1: the create path ----

    // An explicit "None" is accepted today (BotsEndpoints.cs:75 only defaults a *null* field), which is the hole.
    [Fact]
    public async Task CreatingABotBelowTheFloorIsForbiddenAndWritesNoRow()
    {
        using var factory = Factory((MinimumPolicyKey, "CriticalOnly"));
        using var client = factory.CreateAuthenticatedClient();

        var response = await client.PostAsJsonAsync("/api/bots", new
        {
            name = "FloorCreateBot",
            roleDescription = "r",
            systemPrompt = "s",
            approvalPolicy = "None",
        });

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        // The operator has to find the key without grepping source (same style as TurboModePolicyEndpointsTests:74).
        Assert.Contains(MinimumPolicyKey, body, StringComparison.Ordinal);
        // Name-based: DbSeeder plants the built-in bots in every fresh database (DbSeeder.cs:31-37), so a total row
        // count can never be the oracle for "the refusal wrote nothing".
        Assert.False(await HasBotAsync(factory, "FloorCreateBot"));
    }

    // The floor must not over-reach: a policy at or above it is stored as asked.
    [Fact]
    public async Task CreatingABotAtOrAboveTheFloorStillWorks()
    {
        using var factory = Factory((MinimumPolicyKey, "CriticalOnly"));
        using var client = factory.CreateAuthenticatedClient();

        var response = await client.PostAsJsonAsync("/api/bots", new
        {
            name = "FloorCompliantBot",
            roleDescription = "r",
            systemPrompt = "s",
            approvalPolicy = "Always",
        });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var created = await response.Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
        Assert.Equal(ApprovalPolicy.Always, await StoredPolicyAsync(factory, created.GetProperty("id").GetGuid()));
    }

    // An install where nobody mentions the floor must behave exactly as before (#584 AC3's promise).
    [Fact]
    public async Task CreatingABotWithNoneIsStillAllowedWhenNoFloorIsConfigured()
    {
        using var factory = Factory();
        using var client = factory.CreateAuthenticatedClient();

        var response = await client.PostAsJsonAsync("/api/bots", new
        {
            name = "NoFloorBot",
            roleDescription = "r",
            systemPrompt = "s",
            approvalPolicy = "None",
        });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var created = await response.Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
        Assert.Equal(ApprovalPolicy.None, await StoredPolicyAsync(factory, created.GetProperty("id").GetGuid()));
    }

    // A floor that is mentioned but cannot be read restricts instead of opening, like TurboModePolicy.cs:21-26.
    // Fail-closed here means the strictest floor that still allows a bot to run (CriticalOnly): a typo must not
    // silently grant the latitude of None, which is what @Critic's finding 1 on #829 is about.
    [Fact]
    public async Task AnUnreadableFloorRefusesNoneInsteadOfIgnoringIt()
    {
        using var factory = Factory((MinimumPolicyKey, "Sometimes"));
        using var client = factory.CreateAuthenticatedClient();

        var response = await client.PostAsJsonAsync("/api/bots", new
        {
            name = "TypoFloorBot",
            roleDescription = "r",
            systemPrompt = "s",
            approvalPolicy = "None",
        });

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.False(await HasBotAsync(factory, "TypoFloorBot"));
    }

    // ---- AC1: the update path (the second write path that #679's single-path fix missed) ----

    [Fact]
    public async Task UpdatingABotBelowTheFloorIsForbiddenAndKeepsTheStoredValue()
    {
        using var factory = Factory((MinimumPolicyKey, "Always"));
        using var client = factory.CreateAuthenticatedClient();
        var bot = await SeedBotAsync(factory, "FloorUpdateBot", ApprovalPolicy.Always);

        var response = await client.PutAsJsonAsync($"/api/bots/{bot.Id}", new
        {
            name = "FloorUpdateBot",
            roleDescription = "r",
            systemPrompt = "s",
            approvalPolicy = "None",
        });

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains(MinimumPolicyKey, body, StringComparison.Ordinal);
        // A refusal is not a change: the row must still say Always.
        Assert.Equal(ApprovalPolicy.Always, await StoredPolicyAsync(factory, bot.Id));
    }

    // ---- AC1b: the settings-import write path ----

    [Fact]
    public async Task ImportingABotBelowTheFloorStoresAtLeastTheFloor()
    {
        using var factory = Factory((MinimumPolicyKey, "CriticalOnly"));
        using var client = factory.CreateAuthenticatedClient();
        const string bundle = """
            {"mode":"merge","bundle":{"schemaVersion":1,"bots":[{"name":"ImportFloorBot","roleDescription":"r","systemPrompt":"s","approvalPolicy":"None","pluginBindings":[],"mcpServerIds":[]}]}}
            """;

        using var content = new StringContent(bundle, Encoding.UTF8, "application/json");
        var response = await client.PostAsync("/api/settings/import", content);

        response.EnsureSuccessStatusCode();
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
        var stored = await db.Bots.AsNoTracking()
            .Where(b => b.Name == "ImportFloorBot").Select(b => b.ApprovalPolicy).FirstAsync();
        Assert.True(stored >= ApprovalPolicy.CriticalOnly, $"import planted {stored} below the configured floor");
    }

    // ---- AC2: the read path must report what the bot actually does ----

    // A bot stored as None before the floor existed. RuntimeAgentFactory.cs:139 gates propose_critical_decision on
    // the raw stored value, so it runs with no approval today. If only the write path is clamped, the dropdown
    // renders None, shows it as selected, and every save is refused - the display-vs-run split that made #679 wrong.
    [Fact]
    public async Task GettingABotStoredBelowTheFloorReportsTheEffectivePolicy()
    {
        using var factory = Factory((MinimumPolicyKey, "CriticalOnly"));
        using var client = factory.CreateAuthenticatedClient();
        var bot = await SeedBotAsync(factory, "LegacyNoneBot", ApprovalPolicy.None);

        var response = await client.GetFromJsonAsync<JsonElement>($"/api/bots/{bot.Id}", JsonOptions);

        Assert.Equal("CriticalOnly", response.GetProperty("approvalPolicy").GetString());
        // AC2 explicitly: the clamp is effective-only, the stored value is left untouched.
        Assert.Equal(ApprovalPolicy.None, await StoredPolicyAsync(factory, bot.Id));
    }

    // Same for the list endpoint the settings screen actually binds to.
    [Fact]
    public async Task ListingBotsBelowTheFloorReportsTheEffectivePolicy()
    {
        using var factory = Factory((MinimumPolicyKey, "CriticalOnly"));
        using var client = factory.CreateAuthenticatedClient();
        await SeedBotAsync(factory, "LegacyNoneListBot", ApprovalPolicy.None);

        var bots = await client.GetFromJsonAsync<List<JsonElement>>("/api/bots", JsonOptions);

        var bot = Assert.Single(bots!, b => b.GetProperty("name").GetString() == "LegacyNoneListBot");
        Assert.Equal("CriticalOnly", bot.GetProperty("approvalPolicy").GetString());
    }

    // ---- AC2 on the third path: what a successful write answers ----
    // BotsEndpoints.cs:352 defaults its floor parameter to null, so a ToResponse(bot) call echoes the raw row. A PUT
    // that changes only another field of a below-floor bot would then answer None while the next GET answers
    // CriticalOnly: the display-vs-run split #679 was wrong for, moved into the write response itself.

    [Fact]
    public async Task UpdatingAnotherFieldOfABelowFloorBotAnswersTheEffectivePolicy()
    {
        using var factory = Factory((MinimumPolicyKey, "CriticalOnly"));
        using var client = factory.CreateAuthenticatedClient();
        // Seeded directly: this is the pre-floor row, and no write path is allowed to have clamped it yet.
        var bot = await SeedBotAsync(factory, "PartialUpdateBot", ApprovalPolicy.None);

        var response = await client.PutAsJsonAsync($"$/api/bots/{bot.Id}".TrimStart('$'), new
        {
            name = "PartialUpdateBot",
            roleDescription = "changed",
            systemPrompt = "s",
        });

        response.EnsureSuccessStatusCode();
        var updated = await response.Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
        Assert.Equal("CriticalOnly", updated.GetProperty("approvalPolicy").GetString());
        // Still effective-only: the row keeps the value its owner chose.
        Assert.Equal(ApprovalPolicy.None, await StoredPolicyAsync(factory, bot.Id));
    }

    // ---- The refusal must be visible to the operator (#680 AC3's rule, second policy) ----
    // Without an audit entry a floor is unenforceable in practice: nobody can tell whether the policy is working or
    // somebody disabled it. Recorded under its own action so a refusal cannot be read as a change that happened.

    [Fact]
    public async Task ARefusedCreateWritesItsOwnAuditActionAndNotBotCreated()
    {
        using var factory = Factory((MinimumPolicyKey, "CriticalOnly"));
        using var client = factory.CreateAuthenticatedClient();

        var response = await client.PostAsJsonAsync("/api/bots", new
        {
            name = "DeniedCreateAuditBot",
            roleDescription = "r",
            systemPrompt = "s",
            approvalPolicy = "None",
        });

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
        var entries = await db.AuditEntries.AsNoTracking()
            .Where(a => a.BotName == "DeniedCreateAuditBot").ToListAsync();
        var entry = Assert.Single(entries);
        Assert.Equal("bot.policy_denied", entry.Action);
        Assert.Equal("denied", entry.Outcome);
        Assert.Equal("approval-policy", entry.Target);
        // The operator has to see both sides of the refusal: what was asked and what forbids it, by key name.
        Assert.Contains(MinimumPolicyKey, entry.Detail, StringComparison.Ordinal);
        Assert.Contains("None", entry.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARefusedUpdateWritesItsOwnAuditActionAndNotBotUpdated()
    {
        using var factory = Factory((MinimumPolicyKey, "Always"));
        using var client = factory.CreateAuthenticatedClient();
        var bot = await SeedBotAsync(factory, "DeniedUpdateAuditBot", ApprovalPolicy.Always);

        var response = await client.PutAsJsonAsync($"/api/bots/{bot.Id}", new
        {
            name = "DeniedUpdateAuditBot",
            roleDescription = "r",
            systemPrompt = "s",
            approvalPolicy = "None",
        });

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
        var entry = Assert.Single(await db.AuditEntries.AsNoTracking()
            .Where(a => a.BotName == "DeniedUpdateAuditBot" && a.Action != "bot.created").ToListAsync());
        Assert.Equal("bot.policy_denied", entry.Action);
        Assert.Equal("denied", entry.Outcome);
        Assert.Equal(ApprovalPolicy.Always, await StoredPolicyAsync(factory, bot.Id));
    }

    // AC2's run path is asserted at the factory seam in RuntimeAgentFactoryTests: FakeChatClient and
    // StubLlmClientFactory are private nested types of that class, so a copy of this test cannot reach them
    // (CS0246 in the first draft). It belongs beside the policy it raises.

    // ---- AC3: the user-writable file must not lift an administrator's floor ----

    // AC3 without any process-global state: the same composition startup performs. A base source is added in the
    // configureBuilder callback (AsterlyHost.cs:35), then AddUserConfigurationFile layers the user-writable file
    // beside the database last (:48 -> :649-650), which is the order a real install has. The file tries to lift the
    // floor to None; without the restrict-only pin (:662-671) the file wins and the enforcement is a placebo.
    // Keyed on the raw configuration value rather than a helper class, so it fails on behaviour, not compilation.
    [Fact]
    public async Task TheUserFileCannotLiftAnAdministratorsFloor()
    {
        var dir = Directory.CreateTempSubdirectory("asterly-829-userfile-").FullName;
        try
        {
            File.WriteAllText(
                Path.Combine(dir, "appsettings.user.json"),
                """{ "Approval": { "MinimumPolicy": "None" }, "Transfer": { "Note": "from-user" } }""");

            var app = await AsterlyHost.BuildWebApplicationAsync(
                [],
                builder =>
                {
                    builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        [MinimumPolicyKey] = "Always",
                        ["ConnectionStrings:DefaultConnection"] = $"Data Source={Path.Combine(dir, "asterly-829-pin.db")}",
                        ["DataProtection:KeysPath"] = Path.Combine(dir, "keys"),
                    });
                },
                cancellationToken: default,
                machinePolicyRegistryValues: TestMachinePolicy.Absent);

            // The lift is refused (asserted on the value, not on a pin format: "Always" or an ordinal both pass),
            // and the rest of the file still applies: the fix strips a key, it does not ignore the file. Without
            // this second guard the test could pass simply because the user file was never read.
            Assert.NotEqual("None", app.Configuration[MinimumPolicyKey]);
            Assert.Equal("from-user", app.Configuration["Transfer:Note"]);
            await app.DisposeAsync();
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
}
