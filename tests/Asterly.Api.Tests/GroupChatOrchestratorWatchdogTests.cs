using Asterly.Api.Data;
using Asterly.Api.Orchestration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Asterly.Api.Tests;

public partial class GroupChatOrchestratorTests
{
    private static IConfiguration WatchdogConfig(int? maxResumes = null) =>
        new ConfigurationBuilder()
            .AddConfiguration(ResilienceConfig())
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Watchdog:MaxResumes"] = maxResumes?.ToString()
            })
            .Build();

    private static async Task<(List<OrchestratorEvent> Events, List<AuditEntry> Resumes, CountingWriteToolProvider Tools)> RunWatchdogAsync(
        FlakyChatClient client,
        IConfiguration config,
        int maxTurns = 10)
    {
        var (db, conn) = await CreateSqliteDbAsync();
        await using var _ = conn;
        await using var __ = db;
        var endpoint = CreateDefaultEndpoint();
        var bot = CreateBot("BotA", endpoint);
        var room = await SeedRoomAsync(db, endpoint, maxTurns, bot);
        db.PluginRegistryEntries.Add(new PluginRegistryEntry
        {
            Id = Guid.NewGuid(),
            Name = "writer",
            Kind = CountingWriteToolProvider.PluginKind,
            IsEnabled = true,
            ConfigJson = "{}"
        });
        room.PluginBindingsJson = """["writer"]""";
        await db.SaveChangesAsync();

        var tools = new CountingWriteToolProvider();
        var orchestrator = CreateOrchestrator(db, client, pluginProviders: [tools], configuration: config);
        var events = new List<OrchestratorEvent>();
        await foreach (var ev in orchestrator.RunRoomTurnAsync(room.Id, "@BotA go").WithCancellation(new CancellationTokenSource(TimeSpan.FromSeconds(20)).Token))
        {
            events.Add(ev);
        }

        var resumes = await db.AuditEntries.AsNoTracking()
            .Where(a => a.Action == "orchestrator.watchdog.resume")
            .ToListAsync();
        return (events, resumes.OrderBy(a => a.CreatedAt).ToList(), tools);
    }

    [Fact]
    public async Task Watchdog_ToolsExecutedWithoutText_ResumesTheSameBotOnce()
    {
        var client = new FlakyChatClient(
            FlakyChatClient.ToolCall("call-1", CountingWriteToolProvider.ToolName),
            FlakyChatClient.Text(""),
            FlakyChatClient.Text("Wrote the file; it contains 3 lines."));

        var (events, resumes, tools) = await RunWatchdogAsync(client, WatchdogConfig());

        Assert.Equal(1, tools.Invocations);
        Assert.Equal(
            ["(tools executed, no text response)", "Wrote the file; it contains 3 lines."],
            events.OfType<BotMessageEndEvent>().Select(e => e.Content));
        var resume = Assert.Single(resumes);
        Assert.Equal("tools_without_text", resume.Target);
        Assert.Equal("BotA", resume.BotName);
        Assert.Contains(events.OfType<OrchestratorStatusEvent>(), e => e.Status == "watchdog_resume");
        Assert.Equal("Orchestrator finished", Assert.Single(events.OfType<RunFinishedEvent>()).Reason);
        Assert.Empty(events.OfType<RunErrorEvent>());
    }

    [Fact]
    public async Task Watchdog_TransientErrorAfterRetries_ResumesInsteadOfFailingTheRun()
    {
        var client = new FlakyChatClient(
            FlakyChatClient.Fail(TransientError("503")),
            FlakyChatClient.Fail(TransientError("503")),
            FlakyChatClient.Fail(TransientError("503")),
            FlakyChatClient.Text("Recovered."));

        var (events, resumes, _) = await RunWatchdogAsync(client, WatchdogConfig());

        Assert.Empty(events.OfType<RunErrorEvent>());
        Assert.Equal("Recovered.", events.OfType<BotMessageEndEvent>().Last().Content);
        var resume = Assert.Single(resumes);
        Assert.Equal("transient_error", resume.Target);
        Assert.Contains("HTTP 503", resume.Detail);
    }

    [Fact]
    public async Task Watchdog_ConnectionFailure_IsNotResumed_SoTheRunErrorsAfterTheRetries()
    {
        var client = new FlakyChatClient(
            FlakyChatClient.Fail(TransientError("network")),
            FlakyChatClient.Fail(TransientError("network")),
            FlakyChatClient.Fail(TransientError("network")),
            FlakyChatClient.Text("never"));

        var (events, resumes, _) = await RunWatchdogAsync(client, WatchdogConfig());

        Assert.Empty(resumes);
        Assert.DoesNotContain(events.OfType<OrchestratorStatusEvent>(), e => e.Status == "watchdog_resume");
        Assert.Single(events.OfType<RunErrorEvent>());
    }

    [Fact]
    public async Task Watchdog_EmptyResponse_ResumesTheSameBot()
    {
        var client = new FlakyChatClient(FlakyChatClient.Text("  "), FlakyChatClient.Text("Here is the answer."));

        var (events, resumes, _) = await RunWatchdogAsync(client, WatchdogConfig());

        Assert.Equal("Here is the answer.", events.OfType<BotMessageEndEvent>().Last().Content);
        Assert.Equal("empty_response", Assert.Single(resumes).Target);
        Assert.Equal("Orchestrator finished", Assert.Single(events.OfType<RunFinishedEvent>()).Reason);
    }

    [Fact]
    public async Task Watchdog_NonTransientError_IsNotResumed()
    {
        var client = new FlakyChatClient(FlakyChatClient.Fail(TransientError("401")), FlakyChatClient.Text("never"));

        var (events, resumes, _) = await RunWatchdogAsync(client, WatchdogConfig());

        Assert.Equal(1, client.StreamingCalls);
        Assert.Single(events.OfType<RunErrorEvent>());
        Assert.Empty(resumes);
    }

    [Fact]
    public async Task Watchdog_PrematureStopWhileWorkIsInProgress_ResumesTheLastSpeaker()
    {
        var client = new FlakyChatClient(
            FlakyChatClient.Text("Proceeding with the database migration next."),
            FlakyChatClient.Text("Migration file added; nothing else is pending."));

        var (events, resumes, _) = await RunWatchdogAsync(client, WatchdogConfig());

        Assert.Equal(2, events.OfType<BotMessageEndEvent>().Count());
        Assert.Equal("work_in_progress", Assert.Single(resumes).Target);
    }

    [Theory]
    [InlineData("Proceeding with the migration. Should I also drop the old table?")]
    [InlineData("Done: the migration is in place.")]
    public async Task Watchdog_QuestionsAndFinishedWork_AreNotResumed(string reply)
    {
        var client = new FlakyChatClient(FlakyChatClient.Text(reply));

        var (events, resumes, _) = await RunWatchdogAsync(client, WatchdogConfig());

        Assert.Single(events.OfType<BotMessageEndEvent>());
        Assert.Empty(resumes);
    }

    [Fact]
    public async Task Watchdog_StopsAfterMaxResumes()
    {
        // The bot never produces text after its tools: the watchdog gives up after its budget.
        var steps = Enumerable.Range(0, 10)
            .SelectMany(i => new[] { FlakyChatClient.ToolCall($"call-{i}", CountingWriteToolProvider.ToolName), FlakyChatClient.Text("") })
            .ToArray();
        var client = new FlakyChatClient(steps);

        var (events, resumes, tools) = await RunWatchdogAsync(client, WatchdogConfig(maxResumes: 2));

        Assert.Equal(2, resumes.Count);
        Assert.Equal(3, tools.Invocations);
        Assert.Equal("Orchestrator finished", Assert.Single(events.OfType<RunFinishedEvent>()).Reason);
    }

    [Fact]
    public async Task Watchdog_NeverExceedsTheTurnLimit()
    {
        var client = new FlakyChatClient(
            FlakyChatClient.ToolCall("call-1", CountingWriteToolProvider.ToolName),
            FlakyChatClient.Text(""),
            FlakyChatClient.Text("never"));

        var (events, resumes, _) = await RunWatchdogAsync(client, WatchdogConfig(), maxTurns: 1);

        Assert.Single(events.OfType<BotMessageEndEvent>());
        Assert.Empty(resumes);
        Assert.True(Assert.Single(events.OfType<RunFinishedEvent>()).LimitReached);
    }

    [Fact]
    public async Task Watchdog_CanBeDisabled()
    {
        var client = new FlakyChatClient(
            FlakyChatClient.ToolCall("call-1", CountingWriteToolProvider.ToolName),
            FlakyChatClient.Text(""));

        var (events, resumes, _) = await RunWatchdogAsync(client, WatchdogConfig(maxResumes: 0));

        Assert.Single(events.OfType<BotMessageEndEvent>());
        Assert.Empty(resumes);
    }
}
