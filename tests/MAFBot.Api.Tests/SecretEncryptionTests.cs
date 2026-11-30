using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using MAFBot.Api.Data;
using MAFBot.Api.Plugins;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MAFBot.Api.Tests;

/// <summary>
/// Encryption at rest of endpoint API keys, bot override keys and plugin ConfigJson secrets.
/// </summary>
public sealed class SecretEncryptionTests : IDisposable
{
    private const string EndpointKey = "sk-endpoint-plain-0001";
    private const string BotKey = "sk-bot-override-plain-0002";
    private const string PluginToken = "ghp_pluginplaintoken0003";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"mafbot-secrets-{Guid.NewGuid():N}");

    public SecretEncryptionTests() => Directory.CreateDirectory(_root);

    private string DbPath => Path.Combine(_root, "mafbot.db");

    private string KeysA => Path.Combine(_root, "keys-a");

    private string KeysB => Path.Combine(_root, "keys-b");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // Best effort: a locked temp file must not fail the test.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    // ---------------------------------------------------------------- unit level

    [Fact]
    public void SecretProtector_RoundTripsValues_AndIsIdempotent()
    {
        var protector = new SecretProtector(new EphemeralDataProtectionProvider());

        var stored = protector.Protect(EndpointKey);
        Assert.StartsWith(SecretProtector.Prefix, stored);
        Assert.DoesNotContain(EndpointKey, stored);
        Assert.Equal(EndpointKey, protector.Unprotect(stored));
        Assert.Equal(stored, protector.Protect(stored));

        Assert.Null(protector.Protect(null));
        Assert.Equal(string.Empty, protector.Protect(string.Empty));
        // Legacy plaintext (not yet migrated) is returned as is.
        Assert.Equal("legacy-plain", protector.Unprotect("legacy-plain"));
        Assert.False(SecretProtector.IsUnreadable(protector.Unprotect(stored)));
    }

    [Fact]
    public void SecretProtector_WithAnotherKeyring_KeepsCiphertextAndFlagsItUnreadable()
    {
        var stored = new SecretProtector(new EphemeralDataProtectionProvider()).Protect(EndpointKey)!;
        var other = new SecretProtector(new EphemeralDataProtectionProvider());

        var loaded = other.Unprotect(stored);
        Assert.Equal(stored, loaded);
        Assert.True(SecretProtector.IsUnreadable(loaded));
        Assert.Null(SecretProtector.Readable(loaded));
        Assert.Equal("plain", SecretProtector.Readable("plain"));
        // Re-saving an unreadable value must not wrap it again.
        Assert.Equal(stored, other.Protect(loaded));
    }

    [Fact]
    public void SecretProtector_ConfigJson_EncryptsOnlySecretKeys()
    {
        var protector = new SecretProtector(new EphemeralDataProtectionProvider());
        const string config = """{"owner":"acme","token":"ghp_pluginplaintoken0003","nested":{"password":"pw-123456","host":"db"},"timeout":5}""";

        var stored = protector.ProtectConfigJson(config);
        Assert.DoesNotContain(PluginToken, stored);
        Assert.DoesNotContain("pw-123456", stored);
        var node = JsonNode.Parse(stored)!;
        Assert.Equal("acme", node["owner"]!.GetValue<string>());
        Assert.Equal("db", node["nested"]!["host"]!.GetValue<string>());
        Assert.StartsWith(SecretProtector.Prefix, node["token"]!.GetValue<string>());
        Assert.StartsWith(SecretProtector.Prefix, node["nested"]!["password"]!.GetValue<string>());
        Assert.Equal(stored, protector.ProtectConfigJson(stored));

        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(config), JsonNode.Parse(protector.UnprotectConfigJson(stored))));

        var unreadable = new SecretProtector(new EphemeralDataProtectionProvider()).UnprotectConfigJson(stored);
        Assert.True(SecretProtector.HasUnreadableSecret(unreadable));
        Assert.False(SecretProtector.HasUnreadableSecret(config));
        // Plugins see an unreadable secret as absent.
        var map = PluginConfigHelper.ReadStringMap(unreadable);
        Assert.False(map.ContainsKey("token"));
        Assert.Equal("acme", map["owner"]);
    }

    // ---------------------------------------------------------------- host level

    [Fact]
    public async Task Api_StoresSecretsEncryptedAtRest_AndExportsDecryptedOnlyWhenAsked()
    {
        var (endpointId, botId, pluginId) = await SeedSecretsThroughApiAsync(KeysA);

        await AssertEncryptedAtRestAsync(endpointId, botId, pluginId);

        await using var factory = CreateHost(KeysA);
        using var client = factory.CreateAuthenticatedClient();

        var endpoint = await client.GetFromJsonAsync<JsonElement>($"/api/endpoints/{endpointId}", JsonOptions);
        Assert.True(endpoint.GetProperty("hasApiKey").GetBoolean());
        Assert.False(endpoint.GetProperty("secretUnreadable").GetBoolean());

        foreach (var url in new[] { "/api/endpoints", "/api/bots", "/api/plugins", "/api/settings/export", "/api/settings/export?includeSecrets=false", "/api/audit" })
        {
            var raw = await client.GetStringAsync(url);
            AssertNoSecretMaterial(raw, url);
        }

        var full = await client.GetStringAsync("/api/settings/export?includeSecrets=true");
        Assert.Contains(EndpointKey, full);
        Assert.Contains(BotKey, full);
        Assert.Contains(PluginToken, full);
        Assert.DoesNotContain(SecretProtector.Prefix, full);

        // Editing an unrelated field keeps the secret readable and encrypted.
        var put = await client.PutAsJsonAsync($"/api/bots/{botId}", new { name = "SecretBotRenamed", roleDescription = "role", systemPrompt = "p" });
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        Assert.StartsWith(SecretProtector.Prefix, await RawAsync($"SELECT ApiKeyOverride FROM Bots WHERE Id = '{botId.ToString().ToUpperInvariant()}'"));
        Assert.Contains(BotKey, await client.GetStringAsync("/api/settings/export?includeSecrets=true"));
    }

    [Fact]
    public async Task Startup_MigratesMixedPlaintextAndEncryptedValues_Idempotently_WithRestrictedBackup()
    {
        // First start: creates the keyring and an already-encrypted endpoint.
        var (encryptedEndpointId, _, _) = await SeedSecretsThroughApiAsync(KeysA);
        var alreadyEncrypted = await RawAsync($"SELECT ApiKey FROM LlmEndpoints WHERE Id = '{Upper(encryptedEndpointId)}'");

        // Legacy plaintext rows written by an older version.
        var legacyEndpointId = Guid.NewGuid();
        var legacyPluginId = Guid.NewGuid();
        await ExecAsync(
            $$"""
            INSERT INTO LlmEndpoints (Id, Name, Provider, BaseUrl, ApiKey, ModelId, ApiVersion, IsDefault, CreatedAt)
            VALUES ('{{Upper(legacyEndpointId)}}', 'legacy-ep', 'OpenAiCompatible', 'https://legacy.example/v1', 'sk-legacy-plain-1111', 'm', NULL, 0, 0);
            UPDATE Bots SET ApiKeyOverride = 'sk-legacy-bot-2222' WHERE Name = 'SecretBot';
            INSERT INTO PluginRegistryEntries (Id, Name, Kind, EndpointOrCommand, IsEnabled, ConfigJson, CreatedAt)
            VALUES ('{{Upper(legacyPluginId)}}', 'legacy-plugin', 'builtin:github', 'https://api.github.com', 1, '{"owner":"acme","token":"ghp_legacyplaintoken3333"}', 0);
            """);

        var logs = new CapturingLoggerProvider();
        await using (var factory = CreateHost(KeysA, logs))
        {
            using var client = factory.CreateAuthenticatedClient();
            var full = await client.GetStringAsync("/api/settings/export?includeSecrets=true");
            Assert.Contains("sk-legacy-plain-1111", full);
            Assert.Contains("sk-legacy-bot-2222", full);
            Assert.Contains("ghp_legacyplaintoken3333", full);
            Assert.Contains(EndpointKey, full);
        }

        var afterFirst = await SnapshotSecretColumnsAsync();
        Assert.All(afterFirst.Where(v => !string.IsNullOrEmpty(v.Value) && !v.Key.StartsWith("plugin:", StringComparison.Ordinal)), v => Assert.StartsWith(SecretProtector.Prefix, v.Value));
        Assert.Equal(alreadyEncrypted, afterFirst[$"endpoint:{Upper(encryptedEndpointId)}"]);
        Assert.DoesNotContain("ghp_legacyplaintoken3333", afterFirst[$"plugin:{Upper(legacyPluginId)}"]);
        Assert.DoesNotContain("sk-legacy", string.Join('\n', afterFirst.Values));

        // Backup taken before migrating, holding the old plaintext, in a restricted folder.
        var backupDir = DbPath + ".backups";
        var backup = Assert.Single(Directory.GetFiles(backupDir));
        Assert.Equal("sk-legacy-plain-1111", await RawAsync($"SELECT ApiKey FROM LlmEndpoints WHERE Id = '{Upper(legacyEndpointId)}'", backup));
        AssertRestrictedToCurrentUser(backupDir);
        AssertRestrictedToCurrentUser(KeysA);

        var messages = logs.Messages.ToList();
        Assert.Contains(messages, m => m.Contains(backup, StringComparison.OrdinalIgnoreCase) && m.Contains("plaintext", StringComparison.OrdinalIgnoreCase));
        Assert.All(messages, m => AssertNoSecretMaterial(m, "log"));
        Assert.All(messages, m => Assert.DoesNotContain("sk-legacy", m));

        // Second start: nothing left to migrate, no new backup, values untouched.
        await using (var factory = CreateHost(KeysA))
        {
            using var client = factory.CreateAuthenticatedClient();
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/endpoints")).StatusCode);
        }

        Assert.Equal(afterFirst, await SnapshotSecretColumnsAsync());
        Assert.Single(Directory.GetFiles(backupDir));
    }

    [Fact]
    public async Task Startup_LegacyDatabaseWithOldSchema_MigratesPlaintextSecrets()
    {
        var legacyOptions = new DbContextOptionsBuilder<MafBotDbContext>().UseSqlite($"Data Source={DbPath}").Options;
        var endpointId = Guid.NewGuid();
        await using (var legacyDb = new MafBotDbContext(legacyOptions))
        {
            await legacyDb.Database.EnsureCreatedAsync();
            await legacyDb.Database.ExecuteSqlRawAsync("DROP TABLE \"AuditEntries\";");
            legacyDb.LlmEndpoints.Add(new LlmEndpoint
            {
                Id = endpointId,
                Name = "legacy",
                BaseUrl = "https://legacy.example/v1",
                ApiKey = EndpointKey,
                ModelId = "m"
            });
            await legacyDb.SaveChangesAsync();
        }

        SqliteConnection.ClearAllPools();

        await using (var factory = CreateHost(KeysA))
        {
            using var client = factory.CreateAuthenticatedClient();
            var endpoints = await client.GetFromJsonAsync<List<JsonElement>>("/api/endpoints", JsonOptions);
            Assert.True(endpoints!.Single(e => e.GetProperty("name").GetString() == "legacy").GetProperty("hasApiKey").GetBoolean());
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/audit")).StatusCode);
            Assert.DoesNotContain(".backups", await client.GetStringAsync("/api/audit"));
        }

        var stored = await RawAsync($"SELECT ApiKey FROM LlmEndpoints WHERE Id = '{Upper(endpointId)}'");
        Assert.StartsWith(SecretProtector.Prefix, stored);
        Assert.Single(Directory.GetFiles(DbPath + ".backups"));
    }

    [Fact]
    public async Task DifferentKeyring_SecretIsUnreadableButKept_AndReadableAgainWithTheOriginalKeyring()
    {
        var (endpointId, botId, pluginId) = await SeedSecretsThroughApiAsync(KeysA);
        var before = await SnapshotSecretColumnsAsync();

        await using (var factory = CreateHost(KeysB))
        {
            using var client = factory.CreateAuthenticatedClient();

            var endpoint = await client.GetFromJsonAsync<JsonElement>($"/api/endpoints/{endpointId}", JsonOptions);
            Assert.False(endpoint.GetProperty("hasApiKey").GetBoolean());
            Assert.True(endpoint.GetProperty("secretUnreadable").GetBoolean());

            var bot = await client.GetFromJsonAsync<JsonElement>($"/api/bots/{botId}", JsonOptions);
            Assert.False(bot.GetProperty("hasApiKeyOverride").GetBoolean());
            Assert.True(bot.GetProperty("secretUnreadable").GetBoolean());

            var plugin = await client.GetFromJsonAsync<JsonElement>($"/api/plugins/{pluginId}", JsonOptions);
            Assert.True(plugin.GetProperty("secretUnreadable").GetBoolean());

            foreach (var url in new[] { "/api/endpoints", "/api/bots", "/api/plugins", "/api/settings/export", "/api/settings/export?includeSecrets=true" })
            {
                AssertNoSecretMaterial(await client.GetStringAsync(url), url);
            }

            var export = await client.GetFromJsonAsync<JsonElement>("/api/settings/export?includeSecrets=true", JsonOptions);
            var exportedEndpoint = export.GetProperty("endpoints").EnumerateArray().Single(e => e.GetProperty("name").GetString() == "secret-ep");
            Assert.Equal(JsonValueKind.Null, exportedEndpoint.GetProperty("apiKey").ValueKind);

            // Editing other fields (and re-sending the redacted plugin config) never deletes the stored secret.
            Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync($"/api/bots/{botId}", new { name = "SecretBot", roleDescription = "changed", systemPrompt = "p" })).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync($"/api/plugins/{pluginId}", new
            {
                name = "GitHubSecret",
                kind = "builtin:github",
                endpointOrCommand = "https://api.github.com",
                isEnabled = true,
                configJson = plugin.GetProperty("configJson").GetString()
            })).StatusCode);
        }

        Assert.Equal(before, await SnapshotSecretColumnsAsync());

        await using (var factory = CreateHost(KeysA))
        {
            using var client = factory.CreateAuthenticatedClient();
            var endpoint = await client.GetFromJsonAsync<JsonElement>($"/api/endpoints/{endpointId}", JsonOptions);
            Assert.True(endpoint.GetProperty("hasApiKey").GetBoolean());
            Assert.False(endpoint.GetProperty("secretUnreadable").GetBoolean());

            var full = await client.GetStringAsync("/api/settings/export?includeSecrets=true");
            Assert.Contains(EndpointKey, full);
            Assert.Contains(BotKey, full);
            Assert.Contains(PluginToken, full);
        }
    }

    // ---------------------------------------------------------------- helpers

    private WebApplicationFactory<Program> CreateHost(string keysPath, CapturingLoggerProvider? logs = null) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("ConnectionStrings:DefaultConnection", $"Data Source={DbPath}");
            builder.UseSetting("DataProtection:KeysPath", keysPath);
            if (logs is not null)
            {
                builder.ConfigureLogging(logging => logging.AddProvider(logs));
            }
        });

    private async Task<(Guid EndpointId, Guid BotId, Guid PluginId)> SeedSecretsThroughApiAsync(string keysPath)
    {
        await using var factory = CreateHost(keysPath);
        using var client = factory.CreateAuthenticatedClient();

        var ep = await client.PostAsJsonAsync("/api/endpoints", new
        {
            name = "secret-ep",
            provider = "OpenAiCompatible",
            baseUrl = "https://llm.example.com/v1",
            apiKey = EndpointKey,
            modelId = "m1",
            isDefault = false
        });
        Assert.Equal(HttpStatusCode.Created, ep.StatusCode);

        var bot = await client.PostAsJsonAsync("/api/bots", new
        {
            name = "SecretBot",
            roleDescription = "role",
            systemPrompt = "You are SecretBot.",
            apiKeyOverride = BotKey
        });
        Assert.Equal(HttpStatusCode.Created, bot.StatusCode);

        var plugin = await client.PostAsJsonAsync("/api/plugins", new
        {
            name = "GitHubSecret",
            kind = "builtin:github",
            endpointOrCommand = "https://api.github.com",
            isEnabled = true,
            configJson = $$"""{"owner":"acme","repo":"maf","token":"{{PluginToken}}"}"""
        });
        Assert.Equal(HttpStatusCode.Created, plugin.StatusCode);

        static async Task<Guid> IdOf(HttpResponseMessage r) =>
            (await r.Content.ReadFromJsonAsync<JsonElement>(JsonOptions)).GetProperty("id").GetGuid();

        var ids = (await IdOf(ep), await IdOf(bot), await IdOf(plugin));
        await factory.DisposeAsync();
        SqliteConnection.ClearAllPools();
        return ids;
    }

    private async Task AssertEncryptedAtRestAsync(Guid endpointId, Guid botId, Guid pluginId)
    {
        var endpointKey = await RawAsync($"SELECT ApiKey FROM LlmEndpoints WHERE Id = '{Upper(endpointId)}'");
        var botKey = await RawAsync($"SELECT ApiKeyOverride FROM Bots WHERE Id = '{Upper(botId)}'");
        var config = await RawAsync($"SELECT ConfigJson FROM PluginRegistryEntries WHERE Id = '{Upper(pluginId)}'");

        Assert.StartsWith(SecretProtector.Prefix, endpointKey);
        Assert.StartsWith(SecretProtector.Prefix, botKey);
        Assert.DoesNotContain(EndpointKey, endpointKey);
        Assert.DoesNotContain(BotKey, botKey);
        Assert.DoesNotContain(PluginToken, config);
        Assert.StartsWith(SecretProtector.Prefix, JsonNode.Parse(config!)!["token"]!.GetValue<string>());
        Assert.Equal("acme", JsonNode.Parse(config!)!["owner"]!.GetValue<string>());
    }

    private async Task<Dictionary<string, string>> SnapshotSecretColumnsAsync()
    {
        var result = new Dictionary<string, string>();
        await using var conn = new SqliteConnection($"Data Source={DbPath};Pooling=False");
        await conn.OpenAsync();
        foreach (var (prefix, sql) in new[]
                 {
                     ("endpoint", "SELECT Id, ApiKey FROM LlmEndpoints"),
                     ("bot", "SELECT Id, ApiKeyOverride FROM Bots"),
                     ("plugin", "SELECT Id, ConfigJson FROM PluginRegistryEntries")
                 })
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                result[$"{prefix}:{reader.GetString(0)}"] = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
            }
        }

        return result;
    }

    private async Task<string?> RawAsync(string sql, string? dbPath = null)
    {
        await using var conn = new SqliteConnection($"Data Source={dbPath ?? DbPath};Pooling=False");
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return await cmd.ExecuteScalarAsync() as string;
    }

    private async Task ExecAsync(string sql)
    {
        await using var conn = new SqliteConnection($"Data Source={DbPath};Pooling=False");
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    private static string Upper(Guid id) => id.ToString().ToUpperInvariant();

    private static void AssertNoSecretMaterial(string text, string source)
    {
        Assert.False(text.Contains(EndpointKey, StringComparison.Ordinal), $"{source} leaks the endpoint key");
        Assert.False(text.Contains(BotKey, StringComparison.Ordinal), $"{source} leaks the bot key");
        Assert.False(text.Contains(PluginToken, StringComparison.Ordinal), $"{source} leaks the plugin token");
        Assert.False(text.Contains(SecretProtector.Prefix, StringComparison.Ordinal), $"{source} exposes ciphertext");
    }

    private static void AssertRestrictedToCurrentUser(string directory)
    {
        Assert.True(Directory.Exists(directory), $"{directory} must exist");
        if (OperatingSystem.IsWindows())
        {
            var acl = new DirectoryInfo(directory).GetAccessControl();
            Assert.True(acl.AreAccessRulesProtected, "inherited permissions must be removed");
            var user = System.Security.Principal.WindowsIdentity.GetCurrent().User!;
            var rules = acl.GetAccessRules(true, true, typeof(System.Security.Principal.SecurityIdentifier))
                .Cast<System.Security.AccessControl.FileSystemAccessRule>()
                .ToList();
            Assert.NotEmpty(rules);
            foreach (var rule in rules)
            {
                Assert.Equal(user, rule.IdentityReference);
            }
        }
        else
        {
            var mode = File.GetUnixFileMode(directory);
            Assert.Equal(UnixFileMode.None, mode & (UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
                                                     UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute));
        }
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        public ConcurrentQueue<string> Messages { get; } = new();

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(Messages);

        public void Dispose() { }

        private sealed class CapturingLogger(ConcurrentQueue<string> sink) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                sink.Enqueue(formatter(state, exception) + (exception is null ? string.Empty : "\n" + exception));
        }
    }
}
