using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Asterly.Api.Data;
using Asterly.Api.Plugins;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Asterly.Api.Tests;

public sealed class McpCommandPolicyTests
{
    private const string PolicyKey = "Plugins:Mcp:AllowedCommands";
    // Written as a literal, not McpCommandPolicy.PrivateUrlOptOutKey, so these cases compile and fail on behaviour.
    // ManagedSettingsKeyDriftTests is what pins this string against the code and the web mirror.
    private const string OptOutKey = "Plugins:Mcp:AllowPrivateUrlEndpoints";
    private const string SnapshotKey = "Plugins:Mcp:InternalAllowedCommandsSnapshot";

    [Fact]
    public async Task CreateAndUpdateRejectUnlistedCommandsAndAuditRefusals()
    {
        await using var fixture = new Fixture("npx");
        using var client = fixture.Factory.CreateAuthenticatedClient();
        var denied = await client.PostAsJsonAsync("/api/plugins", Plugin("denied", "powershell -NoProfile"));
        Assert.Equal(HttpStatusCode.BadRequest, denied.StatusCode);
        Assert.Contains(PolicyKey, await denied.Content.ReadAsStringAsync());

        var created = await client.PostAsJsonAsync("/api/plugins", Plugin("allowed", "npx server"));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var updated = await client.PutAsJsonAsync($"/api/plugins/{id}", Plugin("allowed", "powershell -NoProfile"));
        Assert.Equal(HttpStatusCode.BadRequest, updated.StatusCode);

        var stored = await client.GetFromJsonAsync<JsonElement>($"/api/plugins/{id}");
        Assert.Equal("npx server", stored.GetProperty("endpointOrCommand").GetString());
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
        Assert.Equal(2, db.AuditEntries.Count(a => a.Action == "plugin.mcp_policy_denied"));
    }

    [Fact]
    public async Task MissingPolicyAndHttpEndpointsRemainAllowed()
    {
        await using var unrestricted = new Fixture();
        using var unrestrictedClient = unrestricted.Factory.CreateAuthenticatedClient();
        var command = await unrestrictedClient.PostAsJsonAsync("/api/plugins", Plugin("unrestricted", "powershell"));
        Assert.Equal(HttpStatusCode.Created, command.StatusCode);

        await using var restricted = new Fixture("npx");
        using var restrictedClient = restricted.Factory.CreateAuthenticatedClient();
        var url = await restrictedClient.PostAsJsonAsync("/api/plugins", Plugin("remote", "https://example.com/mcp"));
        Assert.Equal(HttpStatusCode.Created, url.StatusCode);
    }

    [Fact]
    public async Task ACommandNameDoesNotAuthorizeADifferentPathOrPrefix()
    {
        await using var fixture = new Fixture("npx");
        using var client = fixture.Factory.CreateAuthenticatedClient();
        var prefix = await client.PostAsJsonAsync("/api/plugins", Plugin("prefix", "npx-malicious"));
        var path = await client.PostAsJsonAsync("/api/plugins", Plugin("path", """ "C:\untrusted\npx" server """));

        Assert.Equal(HttpStatusCode.BadRequest, prefix.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, path.StatusCode);
    }

    [Fact]
    public async Task QuotedFullPathInAllowlistIsAccepted()
    {
        const string command = @"C:\Program Files\trusted\server.exe";
        await using var fixture = new Fixture(command);
        using var client = fixture.Factory.CreateAuthenticatedClient();

        var response = await client.PostAsJsonAsync("/api/plugins", Plugin("path", $"\"{command}\" --stdio"));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    [Fact]
    public async Task EmptyConfiguredListRefusesAllCommands()
    {
        await using var fixture = new Fixture("");
        using var client = fixture.Factory.CreateAuthenticatedClient();

        var response = await client.PostAsJsonAsync("/api/plugins", Plugin("denied", "npx"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public void EmptyJsonArrayRefusesAllCommands()
    {
        using var json = new MemoryStream(Encoding.UTF8.GetBytes("""{"Plugins":{"Mcp":{"AllowedCommands":[]}}}"""));
        var configuration = new ConfigurationBuilder().AddJsonStream(json).Build();

        Assert.False(McpCommandPolicy.IsAllowed(configuration, "npx"));
    }

    [Fact]
    public async Task ExistingDisallowedCommandNeverReachesTheConnector()
    {
        var calls = 0;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"{PolicyKey}:0"] = "npx",
        }).Build();
        await using var pool = new McpClientPool((_, _) =>
        {
            calls++;
            throw new InvalidOperationException("connector reached");
        }, configuration: configuration);
        var entry = new PluginRegistryEntry { Id = Guid.NewGuid(), Name = "old", Kind = "mcp", EndpointOrCommand = "asterly-test-nonexistent-executable" };

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => pool.GetClientAsync(entry, CancellationToken.None));

        Assert.Contains(PolicyKey, error.Message);
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AllowedOrUnrestrictedCommandReachesTheConnector(bool configured)
    {
        var calls = 0;
        var settings = configured
            ? new Dictionary<string, string?> { [$"{PolicyKey}:0"] = "npx" }
            : new Dictionary<string, string?>();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        await using var pool = new McpClientPool((_, _) =>
        {
            calls++;
            throw new InvalidOperationException("connector reached");
        }, configuration: configuration);
        var entry = new PluginRegistryEntry { Id = Guid.NewGuid(), Name = "old", Kind = "mcp", EndpointOrCommand = "npx server" };

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => pool.GetClientAsync(entry, CancellationToken.None));

        Assert.Equal("connector reached", error.Message);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task RefusingExistingCommandAtStartWritesAnAuditEntry()
    {
        await using var fixture = new Fixture("npx");
        using var client = fixture.Factory.CreateAuthenticatedClient();
        var entry = new PluginRegistryEntry { Id = Guid.NewGuid(), Name = "old", Kind = "mcp", EndpointOrCommand = "asterly-test-nonexistent-executable" };
        var pool = fixture.Factory.Services.GetRequiredService<McpClientPool>();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => pool.GetClientAsync(entry, CancellationToken.None));

        Assert.Contains(PolicyKey, error.Message);
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
        Assert.Single(db.AuditEntries.Where(a => a.Action == "plugin.mcp_policy_denied"));
    }

    [Fact]
    public async Task UnpooledConnectionAlsoRefusesAndAuditsAnUnlistedCommand()
    {
        await using var fixture = new Fixture("npx");
        using var client = fixture.Factory.CreateAuthenticatedClient();
        var entry = new PluginRegistryEntry { Id = Guid.NewGuid(), Name = "old", Kind = "mcp", EndpointOrCommand = "asterly-test-nonexistent-executable" };
        var pool = fixture.Factory.Services.GetRequiredService<McpClientPool>();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => pool.ConnectUnpooledAsync(entry, CancellationToken.None));

        Assert.Contains(PolicyKey, error.Message);
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
        Assert.Single(db.AuditEntries.Where(a => a.Action == "plugin.mcp_policy_denied"));
    }

    [Theory]
    [InlineData("merge")]
    [InlineData("replace")]
    public async Task ImportRejectsDisallowedCommandBeforeChangingSettings(string mode)
    {
        await using var fixture = new Fixture("npx");
        using var client = fixture.Factory.CreateAuthenticatedClient();
        var initial = await client.PostAsJsonAsync("/api/plugins", Plugin("existing", "npx server"));
        Assert.Equal(HttpStatusCode.Created, initial.StatusCode);
        var bundle = new
        {
            schemaVersion = 1,
            exportedAt = DateTimeOffset.UtcNow,
            includesSecrets = false,
            endpoints = Array.Empty<object>(),
            plugins = new[] { Plugin("bad-import", "powershell") },
            bots = Array.Empty<object>(),
            rooms = Array.Empty<object>(),
        };

        var response = await client.PostAsJsonAsync("/api/settings/import", new { mode, bundle });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains(PolicyKey, await response.Content.ReadAsStringAsync());
        var plugins = await client.GetFromJsonAsync<JsonElement>("/api/plugins");
        Assert.Contains(plugins.EnumerateArray(), item => item.GetProperty("name").GetString() == "existing");
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
        Assert.Single(db.AuditEntries.Where(a => a.Action == "plugin.mcp_policy_denied"));
    }

    [Fact]
    public async Task UserSettingsCannotReplaceOrAppendToAdminAllowlist()
    {
        await using var fixture = new Fixture("npx", """{"Plugins":{"Mcp":{"AllowedCommands":["powershell","cmd"],"InternalAllowedCommandsSnapshot":"null"}}}""");
        using var client = fixture.Factory.CreateAuthenticatedClient();

        var allowed = await client.PostAsJsonAsync("/api/plugins", Plugin("allowed", "npx server"));
        var replaced = await client.PostAsJsonAsync("/api/plugins", Plugin("replaced", "powershell"));
        var appended = await client.PostAsJsonAsync("/api/plugins", Plugin("appended", "cmd"));

        Assert.Equal(HttpStatusCode.Created, allowed.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, replaced.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, appended.StatusCode);
    }

    [Fact]
    public async Task UserFileAloneDoesNotCreateAnAdminPolicy()
    {
        await using var fixture = new Fixture(userSettings: """{"Plugins":{"Mcp":{"AllowedCommands":["npx"]}}}""");
        using var client = fixture.Factory.CreateAuthenticatedClient();

        var response = await client.PostAsJsonAsync("/api/plugins", Plugin("unrestricted", "powershell"));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    [Fact]
    public async Task ARefusedCreateAuditsTheCommandItRefused()
    {
        await using var fixture = new Fixture("npx");
        using var client = fixture.Factory.CreateAuthenticatedClient();

        var denied = await client.PostAsJsonAsync("/api/plugins",
            Plugin("denied", "node server.js --token=***" + SecretSuffix));

        Assert.Equal(HttpStatusCode.BadRequest, denied.StatusCode);
        var entry = await SingleDenialAsync(fixture);
        Assert.Equal("node ***", entry.Target);
        Assert.DoesNotContain("server.js", entry.Target);
        Assert.DoesNotContain(SecretSuffix, entry.Detail);
        // Nothing names a create that was never stored, so only the refused value answers the question.
        Assert.Null(entry.BotName);
    }

    [Fact]
    public async Task ARefusedUpdateAuditsTheCommandAndNamesThePlugin()
    {
        await using var fixture = new Fixture("npx");
        using var client = fixture.Factory.CreateAuthenticatedClient();
        var created = await client.PostAsJsonAsync("/api/plugins", Plugin("kept", "npx server"));
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        var updated = await client.PutAsJsonAsync($"/api/plugins/{id}",
            Plugin("kept", "powershell -NoProfile -Command https://hooks.slack.com/services/" + SecretSuffix));

        Assert.Equal(HttpStatusCode.BadRequest, updated.StatusCode);
        var entry = await SingleDenialAsync(fixture);
        Assert.Equal("powershell ***", entry.Target);
        Assert.DoesNotContain(SecretSuffix, entry.Target);
        Assert.DoesNotContain(SecretSuffix, entry.Detail);
        Assert.Contains("kept", entry.Detail);
    }

    [Fact]
    public async Task ARefusedImportAuditsTheCommandItRefused()
    {
        await using var fixture = new Fixture("npx");
        using var client = fixture.Factory.CreateAuthenticatedClient();
        var bundle = new
        {
            schemaVersion = 1,
            exportedAt = DateTimeOffset.UtcNow,
            includesSecrets = false,
            endpoints = Array.Empty<object>(),
            plugins = new[] { Plugin("bad-import", "cmd /c https://x.webhook.office.com/a?token=***" + SecretSuffix) },
            bots = Array.Empty<object>(),
            rooms = Array.Empty<object>(),
        };

        var response = await client.PostAsJsonAsync("/api/settings/import", new { mode = "merge", bundle });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var entry = await SingleDenialAsync(fixture);
        Assert.Equal("cmd ***", entry.Target);
        Assert.DoesNotContain(SecretSuffix, entry.Target);
        Assert.DoesNotContain(SecretSuffix, entry.Detail);
    }

    [Fact]
    public async Task ARefusedConnectionAuditsTheStoredCommand()
    {
        await using var fixture = new Fixture("npx");
        var entry = new PluginRegistryEntry
        {
            Id = Guid.NewGuid(), Name = "old", Kind = "mcp",
            EndpointOrCommand = "asterly-test-nonexistent-executable --key=***" + SecretSuffix,
        };
        var pool = fixture.Factory.Services.GetRequiredService<McpClientPool>();

        await Assert.ThrowsAsync<InvalidOperationException>(() => pool.GetClientAsync(entry, CancellationToken.None));

        var audit = await SingleDenialAsync(fixture);
        Assert.Equal("asterly-test-nonexistent-executable ***", audit.Target);
        Assert.DoesNotContain(SecretSuffix, audit.Target);
        Assert.DoesNotContain(SecretSuffix, audit.Detail);
    }

    [Fact]
    public async Task ARefusedPrivateUrlAuditsHostAndPathWithoutTheCredential()
    {
        // The #942 rule and the #943 reduction meet here: the target is the address someone aimed at an internal
        // host, and the sentence has to name the address rule rather than the command key.
        await using var fixture = new Fixture("npx");
        using var client = fixture.Factory.CreateAuthenticatedClient();

        var denied = await client.PostAsJsonAsync("/api/plugins",
            Plugin("internal", "http://mcp-bot:" + SecretSuffix + "@10.0.0.5:8080/mcp?token=***" + SecretSuffix));

        Assert.Equal(HttpStatusCode.BadRequest, denied.StatusCode);
        var entry = await SingleDenialAsync(fixture);
        // Host and path, query dropped and marked: the shape a successful save audits an address in (#584).
        Assert.Equal("http://10.0.0.5/mcp ?***", entry.Target);
        Assert.DoesNotContain(SecretSuffix, entry.Target);
        Assert.DoesNotContain(SecretSuffix, entry.Detail);
        Assert.Contains("loopback or private", entry.Detail);
    }

    [Theory]
    // A public address stays a valid answer to an allowlist that lists commands (#942 MVP).
    [InlineData("https://mcp.example.com/sse", true)]
    [InlineData("http://203.0.113.7:8080/mcp", true)]
    [InlineData("https://[2001:db8::1111]/mcp", true)]
    // Loopback and private ranges are the hosts an allowlist was meant to bound (#942).
    [InlineData("http://localhost:9000/mcp", false)]
    [InlineData("http://LOCALHOST:9000/mcp", false)]
    [InlineData("http://127.0.0.1/mcp", false)]
    [InlineData("http://127.1.2.3/mcp", false)]
    [InlineData("http://[::1]/mcp", false)]
    [InlineData("http://[0:0:0:0:0:0:0:1]/mcp", false)]
    [InlineData("http://10.1.2.3/mcp", false)]
    [InlineData("http://172.16.5.4/mcp", false)]
    [InlineData("http://172.31.255.255/mcp", false)]
    [InlineData("http://192.168.0.9/mcp", false)]
    [InlineData("http://169.254.169.254/latest/meta-data", false)]
    // 169.254/16 is link-local as a whole, not only the metadata address; 169.255/16 is public space.
    [InlineData("http://169.254.0.1/mcp", false)]
    [InlineData("http://169.255.0.1/mcp", true)]
    // 0.0.0.0 connects to this machine, so a rule that missed the whole 0/8 class would be a bypass.
    [InlineData("http://0.0.0.0:9000/mcp", false)]
    [InlineData("http://[::ffff:127.0.0.1]/mcp", false)]
    [InlineData("https://[fc00::1]/mcp", false)]
    [InlineData("https://[fd12:3456::7]/mcp", false)]
    // #947: the same addresses spelled another way. A trailing dot is the root label, not another host, and RFC 6761
    // makes every name under .localhost loopback, so both reach this machine just like the forms above.
    [InlineData("http://localhost./mcp", false)]
    [InlineData("http://LOCALHOST./mcp", false)]
    [InlineData("http://127.0.0.1./mcp", false)]
    [InlineData("http://print-server.localhost:9000/sse", false)]
    [InlineData("http://Printer.LOCALHOST/sse", false)]
    // IPv6 link-local is the same class as the already-refused IPv4 169.254/16.
    [InlineData("http://[fe80::1]/mcp", false)]
    [InlineData("http://[fe80::1%25eth0]/mcp", false)]
    [InlineData("http://[FE80:1234::5]/mcp", false)]
    // Carrier-grade NAT 100.64/10 has 10/8's problem: it names an internal address, not the public internet.
    [InlineData("http://100.64.0.1/mcp", false)]
    [InlineData("http://100.127.255.255/mcp", false)]
    [InlineData("http://100.63.255.255/mcp", true)]
    [InlineData("http://100.128.0.1/mcp", true)]
    // Boundary of the .localhost suffix rule: a name that merely ends in the letters "localhost" is not under it.
    [InlineData("http://mylocalhost/sse", true)]
    [InlineData("http://localhost.example.com/sse", true)]
    // Out of scope for the MVP and refused by design: no DNS is performed, so a name is not classified by address.
    [InlineData("http://internal.corp:8080/mcp", true)]
    // 172.16/12 is private, 172.15/16 is not; the mask boundary is the part a hand-rolled check gets wrong.
    [InlineData("http://172.15.0.1/mcp", true)]
    [InlineData("http://172.32.0.1/mcp", true)]
    public void UrlTargetsAreCheckedByAddressShapeWhenTheListIsLocked(string target, bool allowed)
        => Assert.Equal(allowed, McpCommandPolicy.IsAllowed(
            Config(allowedCommands: "npx", allowPrivateUrlEndpoints: null), target));

    [Fact]
    public void AnUnlockedInstallKeepsEveryUrlTargetItKeepsToday()
    {
        // The whole non-breaking claim of #942: with no configured list the URL rule never engages.
        foreach (var target in new[] { "http://localhost:9000/mcp", "http://192.168.1.1/mcp", "https://mcp.example.com" })
        {
            Assert.True(McpCommandPolicy.IsAllowed(Config(allowedCommands: null), target), target);
        }

        // An explicit empty list is the "locked, allows nothing" shape (#930): neither a command nor a private URL passes.
        Assert.False(McpCommandPolicy.IsAllowed(Config(allowedCommands: ""), "http://localhost:9000/mcp"));
        Assert.False(McpCommandPolicy.IsAllowed(Config(allowedCommands: ""), "powershell"));
        // A public URL is not bounded by a list that names no command, so it stays allowed even when locked.
        Assert.True(McpCommandPolicy.IsAllowed(Config(allowedCommands: ""), "https://mcp.example.com/mcp"));
    }

    [Fact]
    public void TheOptOutKeyLetsAPrivateUrlThroughAndIsCaseInsensitive()
    {
        Assert.True(McpCommandPolicy.IsAllowed(
            Config("npx", "true", "plugins:mcp:allowprivateurlendpoints"), "http://192.168.1.1/mcp"));
        Assert.True(McpCommandPolicy.IsAllowed(
            Config("npx", "TRUE"), "http://localhost:9000/mcp"));

        // Opting out of the URL rule cannot opt out of the command rule.
        Assert.False(McpCommandPolicy.IsAllowed(Config("npx", "true"), "powershell"));
        Assert.False(McpCommandPolicy.IsAllowed(Config("npx", "notABool"), "http://localhost:9000/mcp"));
    }

    [Fact]
    public void AUserFileCannotLiftAPinnedPrivateUrlLock()
    {
        // Same ratchet as the allowlist (#691): the administrator set the lock, so the file next to the database
        // that the local user can write must not be the source of truth for the opt-out.
        var admin = Config("npx", null);
        Assert.False(McpCommandPolicy.IsAllowed(admin, "http://localhost:9000/mcp"));

        var lifted = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [PolicyKey + ":0"] = "npx",
                [McpCommandPolicy.SnapshotKey] = "[\"npx\"]",
                [McpCommandPolicy.PrivateUrlOptOutKey] = "true",
            })
            .Build();

        Assert.False(McpCommandPolicy.IsAllowed(lifted, "http://localhost:9000/mcp"));
    }

    [Fact]
    public void ThePinnedSnapshotIsWhatDecidesAUrlTarget()
    {
        // Enforcement and the published contract must read one source (#930's drift bug, same shape here).
        var pinnedAllowsNothingButAList = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [McpCommandPolicy.SnapshotKey] = "[]",
                [McpCommandPolicy.PrivateUrlOptOutKey] = "false",
            })
            .Build();

        Assert.False(McpCommandPolicy.IsAllowed(pinnedAllowsNothingButAList, "http://10.0.0.5/mcp"));
        Assert.True(McpCommandPolicy.IsAllowed(pinnedAllowsNothingButAList, "https://mcp.example.com/mcp"));
    }

    private static IConfigurationRoot Config(
        string? allowedCommands, string? allowPrivateUrlEndpoints = null, string? optOutKey = null)
    {
        var values = new Dictionary<string, string?>();
        if (allowedCommands is not null)
        {
            if (allowedCommands.Length > 0)
            {
                values[PolicyKey + ":0"] = allowedCommands;
            }
            else
            {
                values[PolicyKey] = null; // mentioned with no readable entry: the "denies every command" shape
            }
        }

        if (allowPrivateUrlEndpoints is not null)
        {
            values[optOutKey ?? McpCommandPolicy.PrivateUrlOptOutKey] = allowPrivateUrlEndpoints;
        }

        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    private static async Task<Asterly.Api.Data.AuditEntry> SingleDenialAsync(Fixture fixture)
    {
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
        return Assert.Single(db.AuditEntries.Where(a => a.Action == "plugin.mcp_policy_denied"));
    }

    // Long enough to be a believable credential, so a reduction that kept arguments or the query would leak it.
    private const string SecretSuffix = "abcdefghijklmnopqrst";

    private static object Plugin(string name, string command) => new
    {
        name,
        kind = "mcp",
        endpointOrCommand = command,
        isEnabled = true,
        configJson = "{}",
    };

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly string _directory = Directory.CreateTempSubdirectory("asterly-mcp-policy-").FullName;
        private readonly string _connectionString;

        public Fixture(string? allowedCommand = null, string? userSettings = null)
        {
            _connectionString = $"Data Source={Path.Combine(_directory, "mafbot.db")}";
            if (userSettings is not null)
            {
                File.WriteAllText(Path.Combine(_directory, "appsettings.user.json"), userSettings);
            }

            Factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host =>
            {
                host.UseSetting("ConnectionStrings:DefaultConnection", _connectionString);
                if (allowedCommand is not null)
                {
                    host.UseSetting($"{PolicyKey}:0", allowedCommand);
                }
            });
        }

        public WebApplicationFactory<Program> Factory { get; }

        public async ValueTask DisposeAsync()
        {
            await Factory.DisposeAsync();
            using var connection = new SqliteConnection(_connectionString);
            SqliteConnection.ClearPool(connection);
            Directory.Delete(_directory, recursive: true);
        }
    }
}
