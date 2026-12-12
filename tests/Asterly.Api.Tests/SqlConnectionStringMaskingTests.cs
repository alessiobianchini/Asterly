using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Asterly.Api.Data;
using Asterly.Api.Plugins;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Asterly.Api.Tests;

/// <summary>
/// #379: for builtin:sql-readonly the EndpointOrCommand is a connection string that usually carries the password,
/// but unlike the notifier webhook it was returned by the API and exported without secrets in clear text. It is now
/// masked to everything but the credential keyword, and a masked value sent back means "keep the stored one".
/// </summary>
public partial class SettingsApiTests
{
    private const string SecretPassword = "Sentinel";
    private const string SqlConnectionString = $"Data Source=C:\\data\\orders.db;Password={SecretPassword}";
    private const string MaskedCredential = "Password=" + PluginConfigHelper.RedactedPlaceholder;

    private static async Task<Guid> CreateSqlPluginAsync(HttpClient client, string endpoint)
    {
        var created = await client.PostAsJsonAsync("/api/plugins", new
        {
            name = "sql-orders",
            kind = "builtin:sql-readonly",
            endpointOrCommand = endpoint,
            isEnabled = false,
            configJson = "{}"
        });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        return (await created.Content.ReadFromJsonAsync<JsonElement>(JsonOptions)).GetProperty("id").GetGuid();
    }

    private static async Task<string> StoredEndpointAsync(TestApiFixture fixture, Guid id)
    {
        using var scope = fixture.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
        return (await db.PluginRegistryEntries.AsNoTracking().SingleAsync(p => p.Id == id)).EndpointOrCommand;
    }

    [Theory]
    [InlineData("builtin:sql-readonly", "Data Source=C:\\data\\orders.db;Password=", true)]
    [InlineData("builtin:sql-readonly", "Data Source=C:\\data\\orders.db;Password=Sentinel", false)]
    [InlineData("builtin:sql-readonly", "Data Source=C:\\data\\orders.db", false)]
    [InlineData("builtin:notifier", "", true)]
    [InlineData("builtin:notifier", "https://hooks.example.test/services/TOKEN", false)]
    public async Task PluginResponses_FlagAnEmptySecret_SoARestoredBundleShowsWhatToReEnter(string kind, string endpoint, bool expectedMissing)
    {
        // After a no-secrets replace-import the credential is empty (issue 393): the plugin must say so instead of looking healthy.
        await using var fixture = CreateFixture();
        using var client = fixture.CreateClient();
        var created = await client.PostAsJsonAsync("/api/plugins", new { name = "p1", kind, endpointOrCommand = endpoint, isEnabled = false, configJson = "{}" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);

        var list = await client.GetFromJsonAsync<JsonElement>("/api/plugins", JsonOptions);

        Assert.Equal(expectedMissing, list.EnumerateArray().Single().GetProperty("secretMissing").GetBoolean());
    }

    [Fact]
    public async Task PluginResponses_MaskTheConnectionStringPassword()
    {
        await using var fixture = CreateFixture();
        using var client = fixture.CreateClient();
        var id = await CreateSqlPluginAsync(client, SqlConnectionString);

        var list = await client.GetStringAsync("/api/plugins");
        var one = await client.GetStringAsync($"/api/plugins/{id}");

        Assert.DoesNotContain(SecretPassword, list);
        Assert.DoesNotContain(SecretPassword, one);
        // The database stays identifiable, only the credential is hidden.
        Assert.Contains("orders.db", one);
        Assert.Contains(MaskedCredential, one);
        Assert.Equal(SqlConnectionString, await StoredEndpointAsync(fixture, id));
    }

    [Fact]
    public async Task PluginResponses_MaskThePasswordKeywordAlias()
    {
        await using var fixture = CreateFixture();
        using var client = fixture.CreateClient();
        var id = await CreateSqlPluginAsync(client, $"Data Source=D:\\db\\legacy.sqlite;PWD={SecretPassword}");

        var one = await client.GetStringAsync($"/api/plugins/{id}");

        Assert.DoesNotContain(SecretPassword, one);
        Assert.Contains("legacy.sqlite", one);
    }

    [Fact]
    public async Task SavingTheMaskedValueBack_KeepsTheStoredConnectionString_AndANewValueReplacesIt()
    {
        await using var fixture = CreateFixture();
        using var client = fixture.CreateClient();
        var id = await CreateSqlPluginAsync(client, SqlConnectionString);
        var masked = (await client.GetFromJsonAsync<JsonElement>($"/api/plugins/{id}", JsonOptions))
            .GetProperty("endpointOrCommand").GetString();

        var keep = await client.PutAsJsonAsync($"/api/plugins/{id}", new
        {
            name = "sql-orders",
            kind = "builtin:sql-readonly",
            endpointOrCommand = masked,
            isEnabled = true,
            configJson = "{}"
        });
        Assert.Equal(HttpStatusCode.OK, keep.StatusCode);
        Assert.Equal(SqlConnectionString, await StoredEndpointAsync(fixture, id));

        const string replacement = @"Data Source=\\server\share\orders.db";
        var replace = await client.PutAsJsonAsync($"/api/plugins/{id}", new
        {
            name = "sql-orders",
            kind = "builtin:sql-readonly",
            endpointOrCommand = replacement,
            isEnabled = true,
            configJson = "{}"
        });
        Assert.Equal(HttpStatusCode.OK, replace.StatusCode);
        Assert.Equal(replacement, await StoredEndpointAsync(fixture, id));
    }

    [Fact]
    public async Task Export_OmitsTheConnectionStringPasswordWithoutSecrets_AndKeepsItWithSecrets()
    {
        await using var fixture = CreateFixture();
        using var client = fixture.CreateClient();
        await CreateSqlPluginAsync(client, SqlConnectionString);

        var without = await client.GetStringAsync("/api/settings/export?includeSecrets=false");
        var with = await client.GetStringAsync("/api/settings/export?includeSecrets=true");

        Assert.DoesNotContain(SecretPassword, without);
        Assert.Contains("orders.db", without);
        Assert.Contains(SecretPassword, with);
    }

    [Fact]
    public async Task ImportingAMaskedExport_KeepsTheExistingConnectionString()
    {
        await using var fixture = CreateFixture();
        using var client = fixture.CreateClient();
        var id = await CreateSqlPluginAsync(client, SqlConnectionString);
        var bundle = await client.GetFromJsonAsync<JsonElement>("/api/settings/export?includeSecrets=false", JsonOptions);

        var import = await client.PostAsJsonAsync("/api/settings/import", new { mode = "merge", bundle });

        Assert.Equal(HttpStatusCode.OK, import.StatusCode);
        Assert.Equal(SqlConnectionString, await StoredEndpointAsync(fixture, id));
    }
}
