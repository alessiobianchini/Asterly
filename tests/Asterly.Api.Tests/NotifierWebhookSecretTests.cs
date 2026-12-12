using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Asterly.Api.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Asterly.Api.Tests;

/// <summary>
/// #283: the webhook URL of a notifier plugin is the credential, but it sat in EndpointOrCommand, which was returned
/// by the API and exported without secrets. It is now masked (scheme and host only) in responses and in exports
/// without secrets, and a masked value sent back means "keep the stored URL".
/// </summary>
public partial class SettingsApiTests
{
    private const string NotifierSecret = "https://hooks.example.test/services/T000/B000/FAKESECRETPART";
    private static async Task<Guid> CreateWebhookNotifierAsync(HttpClient client)
    {
        var created = await client.PostAsJsonAsync("/api/plugins", new
        {
            name = "audit-notifier",
            kind = "builtin:notifier",
            endpointOrCommand = NotifierSecret,
            isEnabled = false,
            configJson = "{}"
        });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        return (await created.Content.ReadFromJsonAsync<JsonElement>(JsonOptions)).GetProperty("id").GetGuid();
    }

    private static async Task<string> StoredWebhookEndpointAsync(TestApiFixture fixture, Guid id)
    {
        using var scope = fixture.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
        return (await db.PluginRegistryEntries.AsNoTracking().SingleAsync(p => p.Id == id)).EndpointOrCommand;
    }

    [Fact]
    public async Task PluginResponses_MaskTheWebhookUrl()
    {
        await using var fixture = CreateFixture();
        using var client = fixture.CreateClient();
        var id = await CreateWebhookNotifierAsync(client);

        var list = await client.GetStringAsync("/api/plugins");
        var one = await client.GetStringAsync($"/api/plugins/{id}");

        Assert.DoesNotContain("FAKESECRETPART", list);
        Assert.DoesNotContain("FAKESECRETPART", one);
        Assert.Contains("hooks.example.test", one);
        Assert.Equal(NotifierSecret, await StoredWebhookEndpointAsync(fixture, id));
    }

    [Fact]
    public async Task SavingTheMaskedValueBack_KeepsTheStoredUrl_AndANewUrlReplacesIt()
    {
        await using var fixture = CreateFixture();
        using var client = fixture.CreateClient();
        var id = await CreateWebhookNotifierAsync(client);
        var masked = (await client.GetFromJsonAsync<JsonElement>($"/api/plugins/{id}", JsonOptions)).GetProperty("endpointOrCommand").GetString();

        var keep = await client.PutAsJsonAsync($"/api/plugins/{id}", new { name = "audit-notifier", kind = "builtin:notifier", endpointOrCommand = masked, isEnabled = true, configJson = "{}" });
        Assert.Equal(HttpStatusCode.OK, keep.StatusCode);
        Assert.Equal(NotifierSecret, await StoredWebhookEndpointAsync(fixture, id));

        const string replacement = "https://hooks.example.test/services/NEW/NEW/NEWSECRET";
        var replace = await client.PutAsJsonAsync($"/api/plugins/{id}", new { name = "audit-notifier", kind = "builtin:notifier", endpointOrCommand = replacement, isEnabled = true, configJson = "{}" });
        Assert.Equal(HttpStatusCode.OK, replace.StatusCode);
        Assert.Equal(replacement, await StoredWebhookEndpointAsync(fixture, id));
    }

    [Fact]
    public async Task Export_OmitsTheWebhookUrlWithoutSecrets_AndKeepsItWithSecrets()
    {
        await using var fixture = CreateFixture();
        using var client = fixture.CreateClient();
        await CreateWebhookNotifierAsync(client);

        var without = await client.GetStringAsync("/api/settings/export?includeSecrets=false");
        var with = await client.GetStringAsync("/api/settings/export?includeSecrets=true");

        Assert.DoesNotContain("FAKESECRETPART", without);
        Assert.Contains("FAKESECRETPART", with);
    }

    [Fact]
    public async Task ImportingAMaskedExport_KeepsTheExistingWebhookUrl()
    {
        await using var fixture = CreateFixture();
        using var client = fixture.CreateClient();
        var id = await CreateWebhookNotifierAsync(client);
        var bundle = await client.GetFromJsonAsync<JsonElement>("/api/settings/export?includeSecrets=false", JsonOptions);

        var import = await client.PostAsJsonAsync("/api/settings/import", new { mode = "merge", bundle });

        Assert.Equal(HttpStatusCode.OK, import.StatusCode);
        Assert.Equal(NotifierSecret, await StoredWebhookEndpointAsync(fixture, id));
    }
}
