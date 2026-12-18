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
