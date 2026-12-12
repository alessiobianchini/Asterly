using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Asterly.Api.Data;
using Asterly.Api.Plugins;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Asterly.Api.Tests;

/// <summary>
/// Secrets without a recognisable shape (Jira/DevOps tokens, custom keys) are masked by their exact stored value.
/// Values are unique per test because the set of known secrets is process-wide.
/// </summary>
public sealed class KnownSecretRedactionTests : IAsyncDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"mafbot-known-secrets-{Guid.NewGuid():N}");
    private readonly WebApplicationFactory<Program> _factory;

    public KnownSecretRedactionTests()
    {
        Directory.CreateDirectory(_root);
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.UseSetting("ConnectionStrings:DefaultConnection", $"Data Source={Path.Combine(_root, "mafbot.db")}"));
    }

    public async ValueTask DisposeAsync()
    {
        await _factory.DisposeAsync();
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // Best effort.
        }
    }

    private static string UniqueSecret() => $"Unshaped{Guid.NewGuid():N}";

    [Fact]
    public void RegisteredSecret_IsMaskedWherever_ItAppears()
    {
        var secret = UniqueSecret();
        SecretRedactor.RegisterKnownSecret(secret);

        var redacted = SecretRedactor.Redact($"curl -H 'X-Custom: {secret}' https://jira.example.com && echo {secret}");

        Assert.DoesNotContain(secret, redacted);
        Assert.Equal("curl -H 'X-Custom: ***' https://jira.example.com && echo ***", redacted);
    }

    [Fact]
    public void SecretContainingAnotherSecret_IsMaskedAsAWhole()
    {
        var inner = UniqueSecret();
        var outer = inner + "Tail1234";
        SecretRedactor.RegisterKnownSecret(inner);
        SecretRedactor.RegisterKnownSecret(outer);

        Assert.Equal("a *** b", SecretRedactor.Redact($"a {outer} b"));
    }

    [Fact]
    public void RegisteredSecret_IsMaskedInsideToolArguments()
    {
        var secret = UniqueSecret();
        SecretRedactor.RegisterKnownSecret(secret);

        var json = SecretRedactor.RedactArguments(new Dictionary<string, object?> { ["command"] = $"deploy --key {secret}" });

        Assert.DoesNotContain(secret, json);
    }

    [Theory]
    [InlineData("short7c")]
    [InlineData("enc:v1:CfDJ8ciphertext")]
    [InlineData("")]
    [InlineData(null)]
    public void ShortOrUnreadableValues_AreNotRegistered(string? value)
    {
        SecretRedactor.RegisterKnownSecret(value);

        if (!string.IsNullOrEmpty(value))
        {
            Assert.Equal($"value {value} stays", SecretRedactor.Redact($"value {value} stays"));
        }
    }

    [Fact]
    public void SecretValues_ListsOnlyValuesUnderSecretKeys()
    {
        var values = SecretProtector.SecretValues("""{"baseUrl":"https://x","apiToken":"tok-1","nested":{"password":"pw-2"},"user":"me"}""");

        Assert.Equal(["tok-1", "pw-2"], values);
    }

    [Fact]
    public async Task SavedEndpointKey_IsMaskedByValue()
    {
        var secret = UniqueSecret();
        using var client = _factory.CreateAuthenticatedClient();

        var response = await client.PostAsJsonAsync("/api/endpoints", new
        {
            name = "unshaped",
            provider = "OpenAiCompatible",
            baseUrl = "https://llm.example.com/v1",
            apiKey = secret,
            modelId = "m"
        });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal("key ***", SecretRedactor.Redact($"key {secret}"));
    }

    [Fact]
    public async Task SecretsLoadedFromTheDatabase_AreMaskedByValue()
    {
        var endpointKey = UniqueSecret();
        var pluginToken = UniqueSecret();
        using var client = _factory.CreateAuthenticatedClient();
        var created = await client.PostAsJsonAsync("/api/endpoints", new
        {
            name = "legacy",
            provider = "OpenAiCompatible",
            baseUrl = "https://llm.example.com/v1",
            apiKey = UniqueSecret(),
            modelId = "m"
        });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);

        // Legacy plaintext written behind the app's back: only loading it can make it known.
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
            db.PluginRegistryEntries.Add(new PluginRegistryEntry { Id = Guid.NewGuid(), Name = "legacy-jira", Kind = "builtin:jira", ConfigJson = "{}" });
            await db.SaveChangesAsync();
            var pluginConfig = "{\"apiToken\":\"" + pluginToken + "\"}";
            await db.Database.ExecuteSqlAsync($"UPDATE LlmEndpoints SET ApiKey = {endpointKey} WHERE Name = 'legacy'");
            await db.Database.ExecuteSqlAsync($"UPDATE PluginRegistryEntries SET ConfigJson = {pluginConfig} WHERE Name = 'legacy-jira'");
        }

        Assert.Contains(endpointKey, SecretRedactor.Redact(endpointKey));

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/endpoints")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/plugins")).StatusCode);

        Assert.Equal("***", SecretRedactor.Redact(endpointKey));
        Assert.Equal("***", SecretRedactor.Redact(pluginToken));
    }
}
