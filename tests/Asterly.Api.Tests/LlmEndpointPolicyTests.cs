using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Asterly.Api.Agents;
using Asterly.Api.Data;
using Asterly.Api.Orchestration;
using Asterly.Api.Plugins;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Asterly.Api.Tests;

/// <summary>
/// Issue 1004: <c>Llm:AllowedEndpointHosts</c>. The policy is a security boundary, so the matching rules are pinned
/// on parsed hosts (the userinfo, port, trailing dot, IDN, IPv6 and case tricks that make a string comparison lie),
/// and every place that saves, imports, tests, discovers or calls an LLM endpoint is pinned to the same answer.
/// </summary>
public sealed class LlmEndpointPolicyTests
{
    // Literal, not LlmEndpointPolicy.AllowedHostsKey: ManagedSettingsKeyDriftTests pins this string against the code.
    private const string Key = "Llm:AllowedEndpointHosts";
    private const string SnapshotKey = "Llm:InternalAllowedEndpointHostsSnapshot";

    private static IConfiguration Config(params string[] hosts) =>
        new ConfigurationBuilder().AddInMemoryCollection(hosts.Select(
            (host, index) => KeyValuePair.Create<string, string?>($"{Key}:{index}", host))).Build();

    [Theory]
    // exact host, case-insensitive, with and without port, path and userinfo of the URL itself
    [InlineData("api.example.com", "https://api.example.com/v1", true)]
    [InlineData("API.Example.COM", "https://api.example.com/v1", true)]
    [InlineData("api.example.com", "HTTPS://API.EXAMPLE.COM:8443/v1/", true)]
    [InlineData("api.example.com", "https://key:secret@api.example.com/v1", true)]
    [InlineData("api.example.com", "https://api.example.com./v1", true)]
    [InlineData("api.example.com.", "https://api.example.com/v1", true)]
    [InlineData("api.example.com", "https://other.example.com/v1", false)]
    [InlineData("api.example.com", "https://example.com/v1", false)]
    [InlineData("api.example.com", "https://xapi.example.com/v1", false)]
    [InlineData("api.example.com", "https://api.example.com.evil.example/v1", false)]
    // the userinfo trick: the host of this URL is evil.example, whatever it looks like
    [InlineData("api.example.com", "https://api.example.com@evil.example/v1", false)]
    [InlineData("api.example.com", "https://api.example.com:443@evil.example/v1", false)]
    [InlineData("api.example.com", "https://evil.example\\@api.example.com/v1", false)]
    [InlineData("api.example.com", "https://evil.example#@api.example.com/v1", false)]
    [InlineData("api.example.com", "https://evil.example/?x=@api.example.com", false)]
    // wildcard: subdomains only, never the bare domain, any depth, label boundary respected
    [InlineData("*.example.com", "https://api.example.com/v1", true)]
    [InlineData("*.example.com", "https://a.b.example.com/v1", true)]
    [InlineData("*.Example.COM", "https://API.example.com/v1", true)]
    [InlineData("*.example.com", "https://example.com/v1", false)]
    [InlineData("*.example.com", "https://notexample.com/v1", false)]
    [InlineData("*.example.com", "https://example.com.evil.example/v1", false)]
    [InlineData("*.example.com", "https://evil.example/?h=api.example.com", false)]
    // IDN: unicode and punycode spellings are one host
    [InlineData("bücher.example", "https://xn--bcher-kva.example/v1", true)]
    [InlineData("xn--bcher-kva.example", "https://bücher.example/v1", true)]
    [InlineData("*.bücher.example", "https://api.xn--bcher-kva.example/v1", true)]
    [InlineData("bücher.example", "https://buecher.example/v1", false)]
    // IP literals: IPv4 exact, IPv6 in brackets, canonical forms equal, no wildcard
    [InlineData("127.0.0.1", "http://127.0.0.1:11434/v1", true)]
    [InlineData("127.0.0.1", "http://2130706433/v1", true)]
    [InlineData("127.0.0.1", "http://127.0.0.2/v1", false)]
    [InlineData("[::1]", "http://[::1]:11434/v1", true)]
    [InlineData("[0:0:0:0:0:0:0:1]", "http://[::1]/v1", true)]
    [InlineData("[::1]", "http://[::2]/v1", false)]
    [InlineData("[::ffff:127.0.0.1]", "http://127.0.0.1/v1", true)]
    [InlineData("localhost", "http://LOCALHOST:11434/v1", true)]
    [InlineData("localhost", "http://localhost.evil.example/v1", false)]
    public void HostsAreComparedAsParsedHosts(string entry, string url, bool allowed)
    {
        var decision = LlmEndpointPolicy.Evaluate(Config(entry), url);

        Assert.Equal(allowed, decision.Allowed);
        if (!allowed)
        {
            Assert.Contains(Key, decision.Refusal);
        }
    }

    [Theory]
    [InlineData("*")]
    [InlineData("*.")]
    [InlineData("*.*")]
    [InlineData("*example.com")]
    [InlineData("api.*.example.com")]
    [InlineData("https://api.example.com")]
    [InlineData("api.example.com:443")]
    [InlineData("api.example.com:*")]
    [InlineData("api.example.com/v1")]
    [InlineData("api.example.com\\v1")]
    [InlineData("user@api.example.com")]
    [InlineData("api.example.com?x=1")]
    [InlineData("api .example.com")]
    [InlineData("a..example.com")]
    [InlineData(".example.com")]
    [InlineData("::1")]
    [InlineData("*.127.0.0.1")]
    [InlineData("*.[::1]")]
    [InlineData("[::1]:11434")]
    [InlineData("[fe80::1%eth0]")]
    public void AMalformedEntryDeniesTheWholeList(string badEntry)
    {
        var configuration = Config("api.example.com", badEntry);

        Assert.False(LlmEndpointPolicy.Evaluate(configuration, "https://api.example.com/v1").Allowed);
        Assert.Contains("malformed", LlmEndpointPolicy.Evaluate(configuration, "https://api.example.com/v1").Refusal);
        Assert.Empty(LlmEndpointPolicy.ResolveAllowed(configuration)!);
    }

    [Fact]
    public void AnEmptyListDeniesEverythingAndNoListAllowsEverything()
    {
        using var empty = new MemoryStream("""{"Llm":{"AllowedEndpointHosts":[]}}"""u8.ToArray());
        var emptyConfiguration = new ConfigurationBuilder().AddJsonStream(empty).Build();

        Assert.False(LlmEndpointPolicy.Evaluate(emptyConfiguration, "https://api.example.com/v1").Allowed);
        Assert.True(LlmEndpointPolicy.IsConfigured(emptyConfiguration));

        var none = new ConfigurationBuilder().Build();
        Assert.True(LlmEndpointPolicy.Evaluate(none, "https://api.example.com/v1").Allowed);
        Assert.False(LlmEndpointPolicy.IsConfigured(none));
        Assert.True(LlmEndpointPolicy.Evaluate(null, "https://api.example.com/v1").Allowed);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void ABlankEntryOrAScalarValueIsMalformedNotAbsent(string blank)
    {
        var blankEntry = Config("api.example.com", blank);
        var scalar = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { [Key] = "api.example.com" }).Build();

        Assert.False(LlmEndpointPolicy.Evaluate(blankEntry, "https://api.example.com/v1").Allowed);
        Assert.False(LlmEndpointPolicy.Evaluate(scalar, "https://api.example.com/v1").Allowed);
        Assert.True(LlmEndpointPolicy.IsConfigured(scalar));
    }

    [Theory]
    [InlineData("not a url")]
    [InlineData("ftp://api.example.com/")]
    [InlineData("file:///c:/x")]
    [InlineData("")]
    public void AnAddressThatIsNotHttpIsRefusedWhenAPolicyIsSet(string url)
    {
        Assert.False(LlmEndpointPolicy.Evaluate(Config("api.example.com"), url).Allowed);
    }

    [Fact]
    public void TheRefusalNeverEchoesTheCredentialInTheUrl()
    {
        var refusal = LlmEndpointPolicy.Evaluate(
            Config("api.example.com"), "https://user:topsecret@evil.example/v1?key=topsecret").Refusal;

        Assert.DoesNotContain("topsecret", refusal);
        Assert.Contains("evil.example", refusal);
    }

    [Fact]
    public void ThePinnedSnapshotWinsOverALaterLiveValue()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"{Key}:0"] = "evil.example",
            [SnapshotKey] = """["api.example.com"]""",
        }).Build();

        Assert.True(LlmEndpointPolicy.Evaluate(configuration, "https://api.example.com/v1").Allowed);
        Assert.False(LlmEndpointPolicy.Evaluate(configuration, "https://evil.example/v1").Allowed);
        Assert.Equal(["api.example.com"], LlmEndpointPolicy.ResolveAllowed(configuration)!);
    }

    [Fact]
    public void AnUnreadableSnapshotDeniesEverything()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [SnapshotKey] = "{not json",
        }).Build();

        Assert.False(LlmEndpointPolicy.Evaluate(configuration, "https://api.example.com/v1").Allowed);
    }

    // ---- machine policy (HKLM) -------------------------------------------------------------------------------

    private static MachinePolicy.RegistryOutcome Apply(ConfigurationManager configuration, params (string Name, MachinePolicy.RegistryValue Value)[] values) =>
        MachinePolicy.ApplyRegistry(
            configuration,
            values.ToDictionary(pair => pair.Name, pair => pair.Value, StringComparer.OrdinalIgnoreCase));

    [Fact]
    public void RegistryListIsAcceptedAndPinned()
    {
        var configuration = new ConfigurationManager();

        var outcome = Apply(configuration,
            (Key, new(MachinePolicy.RegistryValueType.MultiString, new[] { " api.example.com ", "*.corp.example" })));

        Assert.Equal(MachinePolicy.RegistryStatus.Applied, outcome.Result);
        Assert.True(LlmEndpointPolicy.Evaluate(configuration, "https://api.example.com/v1").Allowed);
        Assert.True(LlmEndpointPolicy.Evaluate(configuration, "https://x.corp.example/v1").Allowed);
        Assert.False(LlmEndpointPolicy.Evaluate(configuration, "https://corp.example/v1").Allowed);
        Assert.Equal(["api.example.com", "*.corp.example"], LlmEndpointPolicy.ResolveAllowed(configuration)!);
    }

    [Fact]
    public void AnEmptyRegistryListIsAnExplicitDenyAll()
    {
        var configuration = new ConfigurationManager();

        var outcome = Apply(configuration, (Key, new(MachinePolicy.RegistryValueType.MultiString, Array.Empty<string>())));

        Assert.Equal(MachinePolicy.RegistryStatus.Applied, outcome.Result);
        Assert.False(LlmEndpointPolicy.Evaluate(configuration, "https://api.example.com/v1").Allowed);
        Assert.True(LlmEndpointPolicy.IsConfigured(configuration));
    }

    [Theory]
    [InlineData((int)MachinePolicy.RegistryValueType.String, "api.example.com")]
    [InlineData((int)MachinePolicy.RegistryValueType.DWord, 1)]
    public void ARegistryValueOfTheWrongTypeFailsTheSourceClosed(int kind, object value)
    {
        var configuration = new ConfigurationManager();

        var outcome = Apply(configuration, (Key, new((MachinePolicy.RegistryValueType)kind, value)));

        Assert.Equal(MachinePolicy.RegistryStatus.Malformed, outcome.Result);
        Assert.Equal([Key], outcome.InvalidSettings);
        Assert.False(LlmEndpointPolicy.Evaluate(configuration, "https://api.example.com/v1").Allowed);
    }

    [Theory]
    [InlineData("https://api.example.com")]
    [InlineData("api.example.com:443")]
    [InlineData("*")]
    [InlineData("")]
    public void AMalformedRegistryEntryFailsTheWholeSourceClosed(string entry)
    {
        var configuration = new ConfigurationManager();

        var outcome = Apply(configuration,
            (TurboModePolicy.AllowedKey, new(MachinePolicy.RegistryValueType.DWord, 1)),
            (Key, new(MachinePolicy.RegistryValueType.MultiString, new[] { "api.example.com", entry })));

        Assert.Equal(MachinePolicy.RegistryStatus.Malformed, outcome.Result);
        Assert.Equal([Key], outcome.InvalidSettings);
        Assert.False(LlmEndpointPolicy.Evaluate(configuration, "https://api.example.com/v1").Allowed);
        Assert.False(TurboModePolicy.IsAllowed(configuration));
    }

    [Fact]
    public void AnyOtherRejectedRegistryValueAlsoClosesTheLlmPolicy()
    {
        var configuration = new ConfigurationManager();

        var outcome = Apply(configuration, ("Llm:ApiKey", new(MachinePolicy.RegistryValueType.String, "x")));

        Assert.Equal(MachinePolicy.RegistryStatus.RejectedUnknownSettings, outcome.Result);
        Assert.False(LlmEndpointPolicy.Evaluate(configuration, "https://api.example.com/v1").Allowed);
        Assert.True(LlmEndpointPolicy.IsConfigured(configuration));
    }

    [Fact]
    public async Task UserFileCannotWidenTheRegistryListAndTheKeyReportsAsManaged()
    {
        await using var fixture = new Fixture(
            registry: new Dictionary<string, MachinePolicy.RegistryValue>(StringComparer.OrdinalIgnoreCase)
            {
                [Key] = new(MachinePolicy.RegistryValueType.MultiString, new[] { "api.example.com" }),
            },
            userSettings: """{"Llm":{"AllowedEndpointHosts":["evil.example"],"InternalAllowedEndpointHostsSnapshot":"null"}}""");
        var configuration = fixture.Services.GetRequiredService<IConfiguration>();

        Assert.True(LlmEndpointPolicy.Evaluate(configuration, "https://api.example.com/v1").Allowed);
        Assert.False(LlmEndpointPolicy.Evaluate(configuration, "https://evil.example/v1").Allowed);
        Assert.True(fixture.Services.GetRequiredService<LockedSettings>().IsLocked(Key));
    }

    [Fact]
    public async Task WithoutAPolicyNothingChangesAndTheKeyIsNotManaged()
    {
        await using var fixture = new Fixture();
        using var client = fixture.CreateClient();

        var created = await client.PostAsJsonAsync("/api/endpoints", Endpoint("any", "https://anything.example/v1"));

        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.False(fixture.Services.GetRequiredService<LockedSettings>().IsLocked(Key));
    }

    // ---- save paths -------------------------------------------------------------------------------------------

    private static object Endpoint(string name, string baseUrl) =>
        new { name, baseUrl, apiKey = "k", modelId = "m", isDefault = false };

    [Fact]
    public async Task CreateAndUpdateRefuseAnUnlistedHostAndAuditEachRefusal()
    {
        await using var fixture = new Fixture("api.example.com");
        using var client = fixture.CreateClient();

        var denied = await client.PostAsJsonAsync("/api/endpoints", Endpoint("denied", "https://evil.example/v1"));
        Assert.Equal(HttpStatusCode.BadRequest, denied.StatusCode);
        var body = await denied.Content.ReadAsStringAsync();
        Assert.Contains(Key, body);
        Assert.Contains("evil.example", body);

        var created = await client.PostAsJsonAsync("/api/endpoints", Endpoint("ok", "https://api.example.com/v1"));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        var userinfo = await client.PutAsJsonAsync($"/api/endpoints/{id}", Endpoint("ok", "https://api.example.com@evil.example/v1"));
        Assert.Equal(HttpStatusCode.BadRequest, userinfo.StatusCode);

        var stored = await client.GetFromJsonAsync<JsonElement>($"/api/endpoints/{id}");
        Assert.Equal("https://api.example.com/v1", stored.GetProperty("baseUrl").GetString());

        var entries = fixture.Audit("llm.endpoint_policy_denied");
        Assert.Equal(2, entries.Count);
        Assert.All(entries, entry => Assert.Equal("denied", entry.Outcome));
    }

    [Fact]
    public async Task ARefusedSaveAuditsTheAddressWithoutItsCredentials()
    {
        await using var fixture = new Fixture("api.example.com");
        using var client = fixture.CreateClient();

        var denied = await client.PostAsJsonAsync("/api/endpoints", Endpoint("denied", "https://user:topsecret@evil.example/v1?key=topsecret"));

        Assert.Equal(HttpStatusCode.BadRequest, denied.StatusCode);
        var entry = Assert.Single(fixture.Audit("llm.endpoint_policy_denied"));
        Assert.DoesNotContain("topsecret", entry.Target);
        Assert.DoesNotContain("topsecret", entry.Detail);
        Assert.DoesNotContain("topsecret", await denied.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task BotBaseUrlOverrideIsHeldToTheSamePolicy()
    {
        await using var fixture = new Fixture("api.example.com");
        using var client = fixture.CreateClient();

        var denied = await client.PostAsJsonAsync("/api/bots", new { name = "Overrider", baseUrlOverride = "https://evil.example/v1" });
        Assert.Equal(HttpStatusCode.BadRequest, denied.StatusCode);
        Assert.Contains(Key, await denied.Content.ReadAsStringAsync());

        var created = await client.PostAsJsonAsync("/api/bots", new { name = "Fine", baseUrlOverride = "https://api.example.com/v1" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        var updated = await client.PutAsJsonAsync($"/api/bots/{id}", new { name = "Fine", baseUrlOverride = "https://evil.example/v1" });
        Assert.Equal(HttpStatusCode.BadRequest, updated.StatusCode);
        Assert.Equal(2, fixture.Audit("llm.endpoint_policy_denied").Count);
    }

    private static object Bundle(object[] endpoints, object[] bots) => new
    {
        schemaVersion = 1,
        exportedAt = DateTimeOffset.UtcNow,
        includesSecrets = false,
        endpoints,
        plugins = Array.Empty<object>(),
        bots,
        rooms = Array.Empty<object>(),
    };

    private static object ExportedEndpoint(string name, string baseUrl) => new
    {
        name, provider = "OpenAiCompatible", baseUrl, apiKey = (string?)null, modelId = "m", apiVersion = (string?)null, isDefault = false,
    };

    private static object ExportedBot(string name, string? baseUrlOverride) => new
    {
        name, roleDescription = "", systemPrompt = "", isEnabled = true, avatarIcon = "Bot", avatarColor = "#6366f1",
        llmEndpointName = (string?)null, baseUrlOverride, apiKeyOverride = (string?)null, modelIdOverride = (string?)null,
        approvalPolicy = "CriticalOnly", pluginBindings = Array.Empty<string>(), mcpServerIds = Array.Empty<string>(),
    };

    [Theory]
    [InlineData("merge")]
    [InlineData("replace")]
    public async Task ImportRefusesAnUnlistedEndpointHostAndWritesNothing(string mode)
    {
        await using var fixture = new Fixture("api.example.com");
        using var client = fixture.CreateClient();
        var seed = await client.PostAsJsonAsync("/api/endpoints", Endpoint("keep", "https://api.example.com/v1"));
        Assert.Equal(HttpStatusCode.Created, seed.StatusCode);

        var bundle = Bundle([ExportedEndpoint("good", "https://api.example.com/v1"), ExportedEndpoint("bad", "https://evil.example/v1")], []);
        var response = await client.PostAsJsonAsync("/api/settings/import", new { mode, bundle });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains(Key, await response.Content.ReadAsStringAsync());
        var endpoints = await client.GetFromJsonAsync<JsonElement>("/api/endpoints");
        var names = endpoints.EnumerateArray().Select(e => e.GetProperty("name").GetString()).ToArray();
        Assert.Contains("keep", names);
        Assert.DoesNotContain("good", names);
        Assert.DoesNotContain("bad", names);
        Assert.Single(fixture.Audit("llm.endpoint_policy_denied"));
    }

    [Fact]
    public async Task ImportRefusesAnUnlistedBotBaseUrlOverrideAndPreviewReportsItToo()
    {
        await using var fixture = new Fixture("api.example.com");
        using var client = fixture.CreateClient();
        var bundle = Bundle([], [ExportedBot("Overrider", "https://evil.example/v1")]);

        var import = await client.PostAsJsonAsync("/api/settings/import", new { mode = "merge", bundle });
        var preview = await client.PostAsJsonAsync("/api/settings/import/preview", new { mode = "merge", bundle });

        Assert.Equal(HttpStatusCode.BadRequest, import.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, preview.StatusCode);
        Assert.Contains(Key, await preview.Content.ReadAsStringAsync());
        var bots = await client.GetFromJsonAsync<JsonElement>("/api/bots");
        Assert.DoesNotContain(bots.EnumerateArray(), b => b.GetProperty("name").GetString() == "Overrider");
    }

    [Fact]
    public async Task ImportAcceptsListedHosts()
    {
        await using var fixture = new Fixture("*.example.com");
        using var client = fixture.CreateClient();
        var bundle = Bundle([ExportedEndpoint("good", "https://api.example.com/v1")], [ExportedBot("Fine", "https://other.example.com/v1")]);

        var response = await client.PostAsJsonAsync("/api/settings/import", new { mode = "merge", bundle });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    // ---- discovery --------------------------------------------------------------------------------------------

    private sealed class RecordingHandler(Func<Uri, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<Uri> Requested { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requested.Add(request.RequestUri!);
            return Task.FromResult(respond(request.RequestUri!));
        }
    }

    private sealed class HandlerFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private static async Task<Guid> SeedEndpointAsync(Fixture fixture, string name, string baseUrl)
    {
        // Written straight to the store: this models a row saved before the policy was introduced.
        await using var scope = fixture.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
        var endpoint = new LlmEndpoint { Id = Guid.NewGuid(), Name = name, BaseUrl = baseUrl, ModelId = "m", Provider = LlmProviderKind.OpenAiCompatible };
        db.LlmEndpoints.Add(endpoint);
        await db.SaveChangesAsync();
        return endpoint.Id;
    }

    [Fact]
    public async Task ModelDiscoveryOnAStoredUnlistedHostSendsNothingAndAudits()
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"data":[]}""") });
        await using var fixture = new Fixture("api.example.com", handler);
        using var client = fixture.CreateClient();
        var id = await SeedEndpointAsync(fixture, "legacy", "https://evil.example/v1");

        var response = await client.PostAsync($"/api/endpoints/{id}/discover-models", null);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains(Key, await response.Content.ReadAsStringAsync());
        Assert.Empty(handler.Requested);
        Assert.Single(fixture.Audit("llm.endpoint_policy_denied"));
    }

    [Fact]
    public async Task ModelDiscoveryRedirectToAnUnlistedHostIsRefusedBeforeItIsRequested()
    {
        var handler = new RecordingHandler(uri => uri.Host == "api.example.com"
            ? new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new Uri("https://evil.example/v1/models") } }
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"data":[{"id":"x"}]}""") });
        await using var fixture = new Fixture("api.example.com", handler);
        using var client = fixture.CreateClient();
        var id = await SeedEndpointAsync(fixture, "redirecting", "https://api.example.com/v1");

        var response = await client.PostAsync($"/api/endpoints/{id}/discover-models", null);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(["api.example.com"], handler.Requested.Select(uri => uri.Host).ToArray());
    }

    [Fact]
    public async Task ModelDiscoveryOnAListedHostStillWorks()
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"data":[{"id":"gpt-x"}]}""") });
        await using var fixture = new Fixture("api.example.com", handler);
        using var client = fixture.CreateClient();
        var id = await SeedEndpointAsync(fixture, "listed", "https://api.example.com/v1");

        var response = await client.PostAsync($"/api/endpoints/{id}/discover-models", null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    // ---- readiness and doctor probes --------------------------------------------------------------------------

    [Fact]
    public async Task ProbesDoNotContactAnUnlistedHost()
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        var factory = new HandlerFactory(handler);
        var configuration = Config("api.example.com");

        var readiness = await Observability.ProbeLlmEndpointAsync("https://evil.example/v1", factory, default, configuration);
        var auth = await Observability.ProbeLlmEndpointAuthAsync("https://evil.example/v1", "secret-key", factory, default, configuration);

        Assert.Equal("blocked_by_policy", readiness);
        Assert.Equal("blocked_by_policy", auth);
        Assert.Empty(handler.Requested);
        Assert.Equal("reachable", await Observability.ProbeLlmEndpointAsync("https://api.example.com/v1", factory, default, configuration));
        Assert.Equal("reachable", await Observability.ProbeLlmEndpointAuthAsync("https://api.example.com/v1", null, factory, default, configuration));
    }

    [Fact]
    public async Task ReadinessReportsABlockedEndpointAsNotReady()
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        await using var fixture = new Fixture("api.example.com", handler);
        using var client = fixture.CreateClient();
        await SeedEndpointAsync(fixture, "legacy", "https://evil.example/v1");

        var response = await client.GetAsync("/api/health/ready");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Contains("blocked_by_policy", await response.Content.ReadAsStringAsync());
        Assert.Empty(handler.Requested);
    }

    [Fact]
    public async Task DoctorNamesTheBlockedEndpointWithoutProbingIt()
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        await using var fixture = new Fixture("api.example.com", handler);
        using var client = fixture.CreateClient();
        await SeedEndpointAsync(fixture, "legacy", "https://evil.example/v1");

        var report = await client.GetFromJsonAsync<JsonElement>("/api/system/doctor");

        var check = report.GetProperty("checks").EnumerateArray().Single(c => c.GetProperty("name").GetString() == "LLM: legacy");
        Assert.Equal("error", check.GetProperty("status").GetString());
        Assert.Contains(Key, check.GetProperty("message").GetString());
        Assert.DoesNotContain(handler.Requested, uri => uri.Host == "evil.example");
    }

    // ---- call time --------------------------------------------------------------------------------------------

    private static LlmEndpoint Stored(string baseUrl) => new()
    {
        Id = Guid.NewGuid(), Name = "stored", BaseUrl = baseUrl, ModelId = "m", ApiKey = "k", Provider = LlmProviderKind.OpenAiCompatible,
    };

    [Fact]
    public void TheClientFactoryRefusesAnUnlistedHostWithAReadableMessageAndSendsNothing()
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        var factory = new MultiProviderLlmClientFactory(new HandlerFactory(handler), Config("api.example.com"));

        var refusal = Assert.Throws<LlmEndpointPolicyException>(() => factory.CreateClient(Stored("https://evil.example/v1")));

        Assert.Contains(Key, refusal.Message);
        Assert.Empty(handler.Requested);
        Assert.NotNull(factory.CreateClient(Stored("https://api.example.com/v1")));
    }

    [Theory]
    [InlineData(LlmProviderKind.OpenAiCompatible)]
    [InlineData(LlmProviderKind.AzureOpenAI)]
    [InlineData(LlmProviderKind.Anthropic)]
    [InlineData(LlmProviderKind.GoogleGemini)]
    [InlineData(LlmProviderKind.Ollama)]
    public void EveryProviderKindIsHeldToThePolicy(LlmProviderKind provider)
    {
        var factory = new MultiProviderLlmClientFactory(new HandlerFactory(new RecordingHandler(_ => new HttpResponseMessage())), Config("api.example.com"));
        var endpoint = Stored("https://evil.example/v1");
        endpoint.Provider = provider;

        Assert.Throws<LlmEndpointPolicyException>(() => factory.CreateClient(endpoint));
    }

    [Fact]
    public void ABotOverrideToAnUnlistedHostIsRefusedWhenTheAgentIsBuilt()
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        var clients = new MultiProviderLlmClientFactory(new HandlerFactory(handler), Config("api.example.com"));
        var agents = new RuntimeAgentFactory(clients, []);
        var endpoint = Stored("https://api.example.com/v1");
        var bot = new BotDefinition { Id = Guid.NewGuid(), Name = "Dev", BaseUrlOverride = "https://evil.example/v1", ApprovalPolicy = ApprovalPolicy.CriticalOnly };

        var refusal = Assert.Throws<LlmEndpointPolicyException>(() => agents.CreateAgent(bot, endpoint));

        Assert.Contains(Key, refusal.Message);
        Assert.Empty(handler.Requested);
    }

    [Fact]
    public async Task TheRequestHandlerRefusesAHopToAnUnlistedHost()
    {
        var inner = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        using var client = new HttpClient(new LlmEndpointPolicyHandler(Config("api.example.com")) { InnerHandler = inner });

        using var allowed = await client.GetAsync("https://api.example.com/v1/chat");
        var denied = await Assert.ThrowsAsync<LlmEndpointPolicyException>(() => client.GetAsync("https://evil.example/v1/chat"));

        Assert.Contains(Key, denied.Message);
        Assert.Equal(["api.example.com"], inner.Requested.Select(uri => uri.Host).ToArray());
    }

    [Theory]
    [InlineData("MultiProviderLlmClientFactory")]
    [InlineData("llm-model-discovery")]
    [InlineData("Asterly.HealthProbe")]
    public async Task EveryRegisteredLlmClientRefusesAnUnlistedHostBeforeAnyNetworkIo(string clientName)
    {
        await using var fixture = new Fixture("api.example.com");
        using var client = fixture.Services.GetRequiredService<IHttpClientFactory>().CreateClient(clientName);

        var refusal = await Assert.ThrowsAsync<LlmEndpointPolicyException>(
            () => client.GetAsync("https://evil.invalid/v1/models"));

        Assert.Contains(Key, refusal.Message);
    }

    [Fact]
    public async Task CallTimeRefusalsAreAuditedOncePerHostWithinTheWindow()
    {
        await using var fixture = new Fixture("api.example.com");
        var factory = fixture.Services.GetRequiredService<ILlmClientFactory>();

        for (var i = 0; i < 25; i++)
        {
            Assert.Throws<LlmEndpointPolicyException>(() => factory.CreateClient(Stored("https://evil.example/v1")));
        }

        Assert.Throws<LlmEndpointPolicyException>(() => factory.CreateClient(Stored("https://other-evil.example/v1")));
        var entries = fixture.Audit("llm.endpoint_policy_denied");
        Assert.Equal(2, entries.Count);
        await Task.CompletedTask;
    }

    [Fact]
    public void TheAuditorRecordsAgainOnceTheWindowHasPassed()
    {
        var time = new ManualTimeProvider();
        var recorded = 0;
        var auditor = new LlmEndpointDenialAuditor(new CountingScopeFactory(() => recorded++), time);

        auditor.Record("https://evil.example/v1", "stored", "refused");
        auditor.Record("https://evil.example/v2", "stored", "refused");
        time.Advance(LlmEndpointDenialAuditor.Window + TimeSpan.FromSeconds(1));
        auditor.Record("https://evil.example/v1", "stored", "refused");

        Assert.Equal(2, recorded);
    }

    [Fact]
    public void TheHandlerRefusalOfARedirectHopIsAuditedThroughTheSameThrottle()
    {
        var recorded = 0;
        var auditor = new LlmEndpointDenialAuditor(new CountingScopeFactory(() => recorded++), new ManualTimeProvider());
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Llm:AllowedEndpointHosts:0"] = "api.example.com" }).Build();
        var invoker = new HttpMessageInvoker(new LlmEndpointPolicyHandler(config, auditor) { InnerHandler = new NeverSentHandler() });

        for (var i = 0; i < 5; i++)
        {
            Assert.ThrowsAsync<LlmEndpointPolicyException>(() => invoker.SendAsync(new HttpRequestMessage(HttpMethod.Post, "https://evil.example/v1/chat"), default)).GetAwaiter().GetResult();
        }

        Assert.Equal(1, recorded);
    }

    private sealed class NeverSentHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            throw new InvalidOperationException("the request must not be sent");
    }

    private sealed class CountingScopeFactory(Action onScope) : IServiceScopeFactory
    {
        public IServiceScope CreateScope()
        {
            onScope();
            throw new InvalidOperationException("scope refused in test");
        }
    }

    // ---- fixture ----------------------------------------------------------------------------------------------

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly string _directory = Directory.CreateTempSubdirectory("asterly-llm-policy-").FullName;
        private readonly string _connectionString;
        private readonly WebApplication? _app;
        private readonly WebApplicationFactory<Program>? _factory;

        public Fixture(string? allowedHost = null, HttpMessageHandler? handler = null)
        {
            _connectionString = $"Data Source={Path.Combine(_directory, "mafbot.db")}";
            _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host =>
            {
                host.UseSetting("ConnectionStrings:DefaultConnection", _connectionString);
                if (allowedHost is not null)
                {
                    host.UseSetting($"{Key}:0", allowedHost);
                }

                if (handler is not null)
                {
                    host.ConfigureServices(services =>
                    {
                        services.RemoveAll<IHttpClientFactory>();
                        services.AddSingleton<IHttpClientFactory>(new HandlerFactory(handler));
                    });
                }
            });
            Services = _factory.Services;
        }

        /// <summary>Boots the real host with injected registry values, as MachinePolicyTests does.</summary>
        public Fixture(IReadOnlyDictionary<string, MachinePolicy.RegistryValue> registry, string userSettings)
        {
            _connectionString = $"Data Source={Path.Combine(_directory, "mafbot.db")}";
            File.WriteAllText(Path.Combine(_directory, "appsettings.user.json"), userSettings);
            _app = AsterlyHost.BuildWebApplicationAsync(
                [],
                builder => builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:DefaultConnection"] = _connectionString,
                    ["DataProtection:KeysPath"] = Path.Combine(_directory, "keys"),
                }),
                cancellationToken: default,
                machinePolicyRegistryValues: registry).GetAwaiter().GetResult();
            Services = _app.Services;
        }

        public IServiceProvider Services { get; }

        public HttpClient CreateClient() => _factory!.CreateAuthenticatedClient();

        public List<AuditEntry> Audit(string action)
        {
            using var scope = Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
            return db.AuditEntries.Where(a => a.Action == action).ToList();
        }

        public async ValueTask DisposeAsync()
        {
            if (_factory is not null)
            {
                await _factory.DisposeAsync();
            }

            if (_app is not null)
            {
                await _app.DisposeAsync();
            }

            using var connection = new SqliteConnection(_connectionString);
            SqliteConnection.ClearPool(connection);
            Directory.Delete(_directory, recursive: true);
        }
    }
}
