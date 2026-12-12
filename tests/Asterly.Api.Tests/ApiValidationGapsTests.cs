using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace Asterly.Api.Tests;

/// <summary>#293: small validation gaps that let invalid state in or returned a misleading status.</summary>
public partial class SettingsApiTests
{
    private static StringContent RawJson(string json) => new(json, Encoding.UTF8, "application/json");

    [Fact]
    public async Task CreateBot_IntegerApprovalPolicy_IsRejected()
    {
        await using var fixture = CreateFixture();
        using var client = fixture.CreateClient();

        using var response = await client.PostAsync("/api/bots", RawJson("""{"name":"EnumBot","roleDescription":"r","systemPrompt":"s","approvalPolicy":7}"""));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task CreateBot_StringApprovalPolicy_StillWorks()
    {
        await using var fixture = CreateFixture();
        using var client = fixture.CreateClient();

        using var response = await client.PostAsync("/api/bots", RawJson("""{"name":"EnumBot","roleDescription":"r","systemPrompt":"s","approvalPolicy":"Always"}"""));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    [Fact]
    public async Task PutAppSettings_MissingField_IsRejectedAndKeepsTheStoredValue()
    {
        await using var fixture = CreateFixture();
        using var client = fixture.CreateClient();
        (await client.PutAsync("/api/app-settings", RawJson("""{"keepAwakeEnabled":true}"""))).EnsureSuccessStatusCode();

        using var response = await client.PutAsync("/api/app-settings", RawJson("""{"keepAwake":true}"""));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var stored = await client.GetFromJsonAsync<JsonElement>("/api/app-settings", JsonOptions);
        Assert.True(stored.GetProperty("keepAwakeEnabled").GetBoolean());
    }

    [Fact]
    public async Task PostChat_UnknownRoom_Returns404BeforeAnyStream()
    {
        await using var fixture = CreateFixture();
        using var client = fixture.CreateClient();

        using var response = await client.PostAsync($"/api/rooms/{Guid.NewGuid()}/chat", RawJson("""{"message":"hello"}"""));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task DirectRoom_CannotBeEdited()
    {
        await using var fixture = CreateFixture();
        using var client = fixture.CreateClient();
        var bots = await client.GetFromJsonAsync<List<JsonElement>>("/api/bots", JsonOptions);
        var botId = bots![0].GetProperty("id").GetGuid();
        var direct = await (await client.PostAsync($"/api/rooms/direct/{botId}", content: null)).Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
        var roomId = direct.GetProperty("id").GetGuid();

        using var putBots = await client.PutAsync($"/api/rooms/{roomId}/bots", RawJson("""{"botIds":[]}"""));
        using var putRoom = await client.PutAsync($"/api/rooms/{roomId}", RawJson("""{"name":"renamed","maxConsecutiveTurns":3}"""));

        Assert.Equal(HttpStatusCode.BadRequest, putBots.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, putRoom.StatusCode);
        var again = await (await client.PostAsync($"/api/rooms/direct/{botId}", content: null)).Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
        Assert.NotEmpty(again.GetProperty("bots").EnumerateArray());
    }
}
