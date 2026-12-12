using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Asterly.Api.Data;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;

namespace Asterly.Api.Tests;

/// <summary>Issue 283: the notifier webhook URL is a credential, so it is encrypted at rest like the other secrets.</summary>
public sealed class NotifierWebhookEncryptionTests : IDisposable
{
    private const string Webhook = "https://hooks.example.test/services/T000/B000/ENCRYPTMEPLEASE";
    private const string Base = "https://api.example.test/public-base";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"mafbot-notifier-enc-{Guid.NewGuid():N}");

    public NotifierWebhookEncryptionTests() => Directory.CreateDirectory(_root);

    private string DbPath => Path.Combine(_root, "mafbot.db");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private WebApplicationFactory<Program> CreateHost() =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("ConnectionStrings:DefaultConnection", $"Data Source={DbPath}");
            builder.UseSetting("DataProtection:KeysPath", Path.Combine(_root, "keys"));
        });

    private async Task<string?> RawEndpointAsync(string name)
    {
        await using var conn = new SqliteConnection($"Data Source={DbPath};Pooling=False");
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT EndpointOrCommand FROM PluginRegistryEntries WHERE Name = $n";
        cmd.Parameters.AddWithValue("$n", name);
        return await cmd.ExecuteScalarAsync() as string;
    }

    private static async Task<Guid> CreateAsync(HttpClient client, string name, string kind, string endpoint)
    {
        var created = await client.PostAsJsonAsync("/api/plugins", new { name, kind, endpointOrCommand = endpoint, isEnabled = false, configJson = "{}" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        return (await created.Content.ReadFromJsonAsync<JsonElement>(JsonOptions)).GetProperty("id").GetGuid();
    }

    [Fact]
    public async Task NotifierWebhook_IsEncryptedAtRest_AndStillExportedWithSecrets_OtherKindsStayPlain()
    {
        await using (var factory = CreateHost())
        {
            using var client = factory.CreateAuthenticatedClient();
            await CreateAsync(client, "hook", "builtin:notifier", Webhook);
            await CreateAsync(client, "gh", "builtin:github", Base);

            var withSecrets = await client.GetStringAsync("/api/settings/export?includeSecrets=true");
            Assert.Contains(Webhook, withSecrets);
            Assert.DoesNotContain(SecretProtector.Prefix, withSecrets);
            Assert.DoesNotContain("ENCRYPTMEPLEASE", await client.GetStringAsync("/api/plugins"));
        }

        var raw = await RawEndpointAsync("hook");
        Assert.NotNull(raw);
        Assert.StartsWith(SecretProtector.Prefix, raw);
        Assert.DoesNotContain("ENCRYPTMEPLEASE", raw);
        Assert.Equal(Base, await RawEndpointAsync("gh"));
    }

    [Fact]
    public async Task SqlReadOnlyConnectionString_IsEncryptedAtRest_ExportedWithSecrets_AndMigratedFromPlaintext()
    {
        const string conn = "Data Source=orders.db;Password=Sentinel-at-rest";
        await using (var factory = CreateHost())
        {
            using var client = factory.CreateAuthenticatedClient();
            await CreateAsync(client, "sql", "builtin:sql-readonly", conn);
            await CreateAsync(client, "sql-legacy", "builtin:sql-readonly", "Data Source=x.db");
            Assert.Contains(conn, await client.GetStringAsync("/api/settings/export?includeSecrets=true"));
            Assert.DoesNotContain("Sentinel-at-rest", await client.GetStringAsync("/api/plugins"));
        }

        Assert.StartsWith(SecretProtector.Prefix, await RawEndpointAsync("sql"));
        Assert.DoesNotContain("Sentinel-at-rest", await RawEndpointAsync("sql"));

        // A plaintext row written by an older version is encrypted at the next start.
        await using (var db = new SqliteConnection($"Data Source={DbPath};Pooling=False"))
        {
            await db.OpenAsync();
            await using var cmd = db.CreateCommand();
            cmd.CommandText = "UPDATE PluginRegistryEntries SET EndpointOrCommand = $v WHERE Name = 'sql-legacy'";
            cmd.Parameters.AddWithValue("$v", conn);
            await cmd.ExecuteNonQueryAsync();
        }

        await using (var factory = CreateHost())
        {
            using var client = factory.CreateAuthenticatedClient();
            Assert.Contains(conn, await client.GetStringAsync("/api/settings/export?includeSecrets=true"));
        }

        Assert.StartsWith(SecretProtector.Prefix, await RawEndpointAsync("sql-legacy"));
    }

    [Fact]
    public async Task Startup_EncryptsAPlaintextWebhookFromAnOlderVersion()
    {
        await using (var factory = CreateHost())
        {
            using var client = factory.CreateAuthenticatedClient();
            await CreateAsync(client, "legacy-hook", "builtin:notifier", "https://placeholder.example.test/x");
        }

        await using (var conn = new SqliteConnection($"Data Source={DbPath};Pooling=False"))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE PluginRegistryEntries SET EndpointOrCommand = $v WHERE Name = 'legacy-hook'";
            cmd.Parameters.AddWithValue("$v", Webhook);
            await cmd.ExecuteNonQueryAsync();
        }

        await using (var factory = CreateHost())
        {
            using var client = factory.CreateAuthenticatedClient();
            Assert.Contains(Webhook, await client.GetStringAsync("/api/settings/export?includeSecrets=true"));
        }

        var raw = await RawEndpointAsync("legacy-hook");
        Assert.StartsWith(SecretProtector.Prefix, raw);
        Assert.DoesNotContain("ENCRYPTMEPLEASE", raw);
    }
}
