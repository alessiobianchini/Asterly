using Asterly.Api.Agents;
using Microsoft.Extensions.AI;

namespace Asterly.Api.Tests;

public sealed class ResearchSubagentToolTests
{
    private static AIFunction Tool(string name) => AIFunctionFactory.Create(() => "x", name);

    [Fact]
    public async Task ReturnsTheHelpersAnswer_AndOnlyHandsOverReadOnlyTools()
    {
        var client = new RecordingClient("the answer");
        var research = ResearchSubagent.Create(client, [Tool("room_read_file"), Tool("room_search_code"), Tool("room_write_file"), Tool("terminal_exec")]);

        var result = await research.InvokeAsync(new AIFunctionArguments { ["question"] = "where is X defined?" });

        Assert.Equal("research_subtask", research.Name);
        Assert.Equal("the answer", result?.ToString());
        Assert.Contains("where is X defined?", string.Join("\n", client.Messages));
        Assert.Equal(["room_read_file", "room_search_code"], client.ToolNames.Order(StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public async Task LongAnswersAreTruncated_SoTheCallersContextStaysSmall()
    {
        var research = ResearchSubagent.Create(new RecordingClient(new string('a', 10_000)), [Tool("room_read_file")], maxAnswerChars: 500);

        var result = (await research.InvokeAsync(new AIFunctionArguments { ["question"] = "q" }))?.ToString() ?? "";

        Assert.InRange(result.Length, 500, 700);
        Assert.Contains("truncated", result, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ATimeoutIsReportedAsText_InsteadOfFailingTheCallersTurn()
    {
        var research = ResearchSubagent.Create(new HangingClient(), [Tool("room_read_file")], timeout: TimeSpan.FromMilliseconds(100));

        var result = (await research.InvokeAsync(new AIFunctionArguments { ["question"] = "q" }))?.ToString() ?? "";

        Assert.Contains("timed out", result, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task HelperUsageWithProviderTokens_LandsInTheRunMeterUnderItsEndpoint()
    {
        var meter = new Asterly.Api.Orchestration.RunTokenMeter();
        var client = new RecordingClient("the answer", new UsageDetails { InputTokenCount = 3, OutputTokenCount = 7 });
        var research = ResearchSubagent.Create(client, [Tool("room_read_file")], tokenMeter: meter, endpointName: "ep-a");

        await research.InvokeAsync(new AIFunctionArguments { ["question"] = "q" });

        Assert.Equal(10, meter.Total);
        Assert.Equal(10, meter.TotalFor("ep-a"));
        Assert.False(meter.Estimated);
    }

    [Fact]
    public async Task HelperUsageWithoutProviderTokens_IsEstimatedIntoTheRunMeter()
    {
        var meter = new Asterly.Api.Orchestration.RunTokenMeter();
        var research = ResearchSubagent.Create(new RecordingClient("the answer"), [Tool("room_read_file")], tokenMeter: meter, endpointName: "ep-a");

        var before = meter.Total;
        var result = (await research.InvokeAsync(new AIFunctionArguments { ["question"] = "how do I set X?" }))?.ToString();

        Assert.Equal("the answer", result);
        Assert.True(meter.Total > before, $"the helper added no tokens to the run meter (total still {before})");
        Assert.True(meter.Estimated);
    }

    [Fact]
    public async Task HelperCallsWithoutAMeter_StillAnswer()
    {
        var research = ResearchSubagent.Create(new RecordingClient("the answer"), [Tool("room_read_file")]);

        var result = (await research.InvokeAsync(new AIFunctionArguments { ["question"] = "q" }))?.ToString();

        Assert.Equal("the answer", result);
    }

    [Fact]
    public void ABotWithRoomFilesystemTools_GetsTheHelper_AndABotWithoutReadToolsDoesNot()
    {
        var endpoint = new Asterly.Api.Data.LlmEndpoint { Id = Guid.NewGuid(), Name = "e", BaseUrl = "http://localhost:8000/v1", ApiKey = "k", ModelId = "m" };
        var factory = new RuntimeAgentFactory(new OpenAiCompatibleClientFactory(), []);
        var bot = new Asterly.Api.Data.BotDefinition { Id = Guid.NewGuid(), Name = "Dev", ApprovalPolicy = Asterly.Api.Data.ApprovalPolicy.CriticalOnly };

        var withFolders = factory.CreateAgent(bot, endpoint, allowedFolders: [Path.GetTempPath()]).GetService<ChatOptions>()!.Tools!.Select(t => t.Name).ToList();
        var without = factory.CreateAgent(bot, endpoint).GetService<ChatOptions>()!.Tools!.Select(t => t.Name).ToList();

        Assert.Contains("research_subtask", withFolders);
        Assert.DoesNotContain("research_subtask", without);
    }

    [Fact]
    public async Task TwoHelpersAtOnce_AccountBothSums_InTheRunMeter()
    {
        // ResearchSubagent.MaxConcurrent is 2, so two calls really do overlap; the barrier proves the overlap instead
        // of hoping for it - each helper answers only once both have arrived.
        var meter = new Asterly.Api.Orchestration.RunTokenMeter();
        using var bothArrived = new Barrier(2);
        var client = new BarrierClient(bothArrived, new UsageDetails { TotalTokenCount = 40 });
        var research = ResearchSubagent.Create(client, [Tool("room_read_file")], timeout: TimeSpan.FromSeconds(30), tokenMeter: meter, endpointName: "ep-a");

        var calls = Enumerable.Range(0, 2).Select(_ => Task.Run(async () =>
        {
            var answer = await research.InvokeAsync(new AIFunctionArguments { ["question"] = "q" });
            Assert.Equal("the answer", answer?.ToString());
        })).ToArray();

        await Task.WhenAll(calls);

        Assert.Equal(80, meter.Total);
        Assert.Equal(80, meter.TotalFor("ep-a"));
        Assert.False(meter.Estimated);
    }

    private sealed class RecordingClient(string answer, UsageDetails? usage = null) : IChatClient
    {
        public List<string> Messages { get; } = [];
        public List<string> ToolNames { get; } = [];

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Messages.AddRange(messages.Select(m => m.Text));
            ToolNames.AddRange(options?.Tools?.Select(t => t.Name) ?? []);
            var response = new ChatResponse(new ChatMessage(ChatRole.Assistant, answer));
            if (usage is not null)
            {
                response.Usage = usage;
            }
            return Task.FromResult(response);
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class BarrierClient(Barrier bothArrived, UsageDetails usage) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            bothArrived.SignalAndWait(cancellationToken);
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "the answer")) { Usage = usage });
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class HangingClient : IChatClient
    {
        public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return new ChatResponse();
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
