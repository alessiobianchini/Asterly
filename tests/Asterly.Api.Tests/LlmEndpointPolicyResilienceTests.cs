using System.ClientModel;
using System.Net;
using Asterly.Api.Agents;
using Asterly.Api.Data;
using Asterly.Api.Orchestration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Asterly.Api.Tests;

/// <summary>
/// A policy refusal is an answer, not an outage: retrying it or parking the room for outage recovery would show
/// "did not respond in time" instead of the administrator's message (issue 1004 review).
/// </summary>
public partial class GroupChatOrchestratorTests
{
    private const string PolicyRefusalText = "LLM endpoint host 'evil.example' is not allowed by Llm:AllowedEndpointHosts. Allowed hosts: api.example.com.";

    private static Exception[] WrappedPolicyRefusals() =>
    [
        new LlmEndpointPolicyException(PolicyRefusalText),
        new HttpRequestException("send failed", new LlmEndpointPolicyException(PolicyRefusalText)),
        new ClientResultException("pipeline failed", null, new LlmEndpointPolicyException(PolicyRefusalText)),
        new ClientResultException("pipeline failed", null, new HttpRequestException("x", new InvalidOperationException("y", new LlmEndpointPolicyException(PolicyRefusalText)))),
        new AggregateException(new LlmEndpointPolicyException(PolicyRefusalText)),
    ];

    public static TheoryData<int> PolicyRefusalShapes() => new(Enumerable.Range(0, 5));

    [Theory]
    [MemberData(nameof(PolicyRefusalShapes))]
    public void Classify_APolicyRefusalIsNeverATransientFailure_HoweverItIsWrapped(int shape)
    {
        Assert.Null(LlmResilience.Classify(WrappedPolicyRefusals()[shape]));
    }

    [Theory]
    [MemberData(nameof(PolicyRefusalShapes))]
    public async Task RunRoomTurnAsync_APolicyRefusalInsideACall_EndsTheRunWithTheReadableMessage_WithoutRetryOrOutage(int shape)
    {
        var registry = new LlmOutageRegistry();
        var client = new FlakyChatClient(Enumerable.Repeat(FlakyChatClient.Fail(WrappedPolicyRefusals()[shape]), 5).ToArray());

        var (events, _) = await RunFlakyAsync(client, ResilienceConfig(maxAttempts: 3), outageRegistry: registry);

        Assert.Equal(1, client.StreamingCalls);
        var error = Assert.Single(events.OfType<RunErrorEvent>()).Error;
        Assert.Contains("Llm:AllowedEndpointHosts", error);
        Assert.DoesNotContain("did not respond", error);
        Assert.DoesNotContain("resume this room", error);
        Assert.DoesNotContain(events.OfType<OrchestratorStatusEvent>(), e => e.Status == "retrying");
        Assert.Empty(registry.Snapshot());
    }

    [Fact]
    public async Task RunRoomTurnAsync_ASpeakerSelectionRefusal_IsNotRetried()
    {
        var client = new FlakyChatClient();
        client.ResponseSteps.Enqueue(FlakyChatClient.Throw(new HttpRequestException("send failed", new LlmEndpointPolicyException(PolicyRefusalText))));
        client.ResponseSteps.Enqueue(FlakyChatClient.Reply("BotA"));

        var (events, _) = await RunFlakyAsync(client, ResilienceConfig(maxAttempts: 3), maxTurns: 2,
            setup: (db, room) => { });

        Assert.True(client.ResponseCalls <= 1, $"the refusal was retried: {client.ResponseCalls} calls");
        Assert.DoesNotContain(events.OfType<OrchestratorStatusEvent>(), e => e.Status == "retrying");
    }

    /// <summary>The row was saved before the policy existed: the real factory refuses it when the agent is built.</summary>
    [Fact]
    public async Task RunRoomTurnAsync_AStoredEndpointOnAnUnlistedHost_FailsReadablyWithoutAnyRequestOrOutage()
    {
        var (db, conn) = await CreateSqliteDbAsync();
        await using var _ = conn;
        await using var __ = db;
        var endpoint = CreateDefaultEndpoint();
        endpoint.BaseUrl = "https://evil.example/v1";
        var bot = CreateBot("BotA", endpoint);
        var room = await SeedRoomAsync(db, endpoint, 1, bot);
        var requests = 0;
        var policy = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Llm:AllowedEndpointHosts:0"] = "api.example.com",
        }).Build();
        var clients = new MultiProviderLlmClientFactory(new CountingHttpClientFactory(() => requests++), policy);
        var registry = new LlmOutageRegistry();

        var services = new ServiceCollection();
        var connectionString = db.Database.GetDbConnection().ConnectionString;
        services.AddScoped(_ => new AsterlyDbContext(new DbContextOptionsBuilder<AsterlyDbContext>().UseSqlite(connectionString).Options));
        services.AddSingleton<ILlmClientFactory>(clients);
        services.AddSingleton<IRuntimeAgentFactory>(new RuntimeAgentFactory(clients, null, configuration: TestConfiguration.NoFloor()));
        services.AddSingleton<IConfiguration>(ResilienceConfig());
        var orchestrator = new GroupChatOrchestrator(
            services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            new SpeakerSelector(clients), new InMemoryRunRegistry(), registry);

        var events = new List<OrchestratorEvent>();
        await foreach (var ev in orchestrator.RunRoomTurnAsync(room.Id, "@BotA go"))
        {
            events.Add(ev);
        }

        var error = Assert.Single(events.OfType<RunErrorEvent>()).Error;
        Assert.Contains("Llm:AllowedEndpointHosts", error);
        Assert.Contains("evil.example", error);
        Assert.Equal(0, requests);
        Assert.Empty(registry.Snapshot());
        Assert.DoesNotContain(events.OfType<OrchestratorStatusEvent>(), e => e.Status == "retrying");
    }

    /// <summary>
    /// A listed host that answers 302 to an unlisted one: the redirect vetting of the inference path refuses the hop, so
    /// no request reaches the unlisted host, the answer is not retried and no outage is recorded.
    /// </summary>
    [Fact]
    public async Task RunRoomTurnAsync_AListedHostRedirectingToAnUnlistedOne_NeverReachesItAndIsNotAnOutage()
    {
        var (db, conn) = await CreateSqliteDbAsync();
        await using var _ = conn;
        await using var __ = db;
        var endpoint = CreateDefaultEndpoint();
        endpoint.BaseUrl = "https://api.example.com/v1";
        var bot = CreateBot("BotA", endpoint);
        var room = await SeedRoomAsync(db, endpoint, 1, bot);
        var hosts = new List<string>();
        var policy = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Llm:AllowedEndpointHosts:0"] = "api.example.com",
        }).Build();
        // The same layering the host registers: redirect vetting outside, the allowlist handler inside it.
        var pipeline = new Asterly.Api.Plugins.EndpointRedirectPolicy
        {
            InnerHandler = new LlmEndpointPolicyHandler(policy)
            {
                InnerHandler = new RecordingRedirectHandler(hosts, "https://evil.example/v1/chat/completions"),
            },
        };
        var clients = new MultiProviderLlmClientFactory(new PipelineHttpClientFactory(pipeline), policy);
        var registry = new LlmOutageRegistry();

        var services = new ServiceCollection();
        var connectionString = db.Database.GetDbConnection().ConnectionString;
        services.AddScoped(_ => new AsterlyDbContext(new DbContextOptionsBuilder<AsterlyDbContext>().UseSqlite(connectionString).Options));
        services.AddSingleton<ILlmClientFactory>(clients);
        services.AddSingleton<IRuntimeAgentFactory>(new RuntimeAgentFactory(clients, null, configuration: TestConfiguration.NoFloor()));
        services.AddSingleton<IConfiguration>(ResilienceConfig(maxAttempts: 3));
        var orchestrator = new GroupChatOrchestrator(
            services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            new SpeakerSelector(clients), new InMemoryRunRegistry(), registry);

        var events = new List<OrchestratorEvent>();
        await foreach (var ev in orchestrator.RunRoomTurnAsync(room.Id, "@BotA go"))
        {
            events.Add(ev);
        }

        Assert.DoesNotContain("evil.example", hosts);
        Assert.Single(events.OfType<RunErrorEvent>());
        Assert.Equal(["api.example.com"], hosts.Distinct().ToArray());
        Assert.DoesNotContain(events.OfType<OrchestratorStatusEvent>(), e => e.Status == "retrying");
        Assert.Empty(registry.Snapshot());
    }

    private sealed class CountingHttpClientFactory(Action onClient) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
        {
            onClient();
            return new HttpClient(new HttpClientHandler());
        }
    }

    private sealed class PipelineHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class RecordingRedirectHandler(List<string> hosts, string redirectTo) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            hosts.Add(request.RequestUri!.Host);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new Uri(redirectTo) } });
        }
    }
}
