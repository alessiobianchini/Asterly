using System.ClientModel.Primitives;
using System.Net;
using Asterly.Api.Agents;
using Asterly.Api.Data;
using Asterly.Api.Endpoints;
using Asterly.Api.Orchestration;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using OpenAI;

namespace Asterly.Api.Tests;

public class RoomMemoryCompactionSettingsTests
{
    private static IConfiguration Config(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(v => v.Key, v => (string?)v.Value)).Build();

    [Fact]
    public void DefaultsGiveTheModelTimeToReasonAndLeaveThinkingAlone()
    {
        var settings = CompactionSettings.Read(Config());

        Assert.Equal(TimeSpan.FromSeconds(180), settings.Timeout);
        Assert.False(settings.DisablesThinkingFor("vllm-internal"));
    }

    [Fact]
    public void ReadsTimeoutAndTheEndpointsThatShouldNotThink()
    {
        var settings = CompactionSettings.Read(Config(
            ("Compaction:TimeoutSeconds", "240"),
            ("Compaction:DisableThinkingForEndpoints:0", "vllm-internal")));

        Assert.Equal(TimeSpan.FromSeconds(240), settings.Timeout);
        Assert.True(settings.DisablesThinkingFor("VLLM-Internal"));
        Assert.False(settings.DisablesThinkingFor("freellmapi"));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-5")]
    [InlineData("abc")]
    public void InvalidTimeoutFallsBackToTheDefault(string value) =>
        Assert.Equal(TimeSpan.FromSeconds(180), CompactionSettings.Read(Config(("Compaction:TimeoutSeconds", value))).Timeout);

    private sealed class FailingClient : IChatClient
    {
        public int Calls { get; private set; }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<Microsoft.Extensions.AI.ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Calls++;
            throw new InvalidOperationException("model unavailable");
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<Microsoft.Extensions.AI.ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }

    private static (ChatRoom Room, List<Asterly.Api.Data.ChatMessage> Slice) RoomWithSlice()
    {
        var room = new ChatRoom { Id = Guid.NewGuid(), Name = "R", MemorySummary = string.Empty };
        var slice = new List<Asterly.Api.Data.ChatMessage>
        {
            new() { Id = Guid.NewGuid(), ChatRoomId = room.Id, Role = "user", SenderName = "User", Content = "hello", CreatedAt = DateTimeOffset.UtcNow },
        };
        return (room, slice);
    }

    private sealed class ManualTime(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    [Fact]
    public async Task AFailedCompactionBacksOffInsteadOfStallingEveryRun()
    {
        var (room, slice) = RoomWithSlice();
        var client = new FailingClient();
        var time = new ManualTime(new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero));

        Task<bool> Try() => RoomMemoryCompactor.TryCompactAsync(
            null!, room, slice, client, NullLogger.Instance, CancellationToken.None, timeProvider: time);

        Assert.False(await Try());
        Assert.Equal(1, client.Calls);

        time.Advance(TimeSpan.FromMinutes(2));
        Assert.False(await Try());
        Assert.Equal(1, client.Calls); // still cooling down: no new LLM call, the run is not delayed

        time.Advance(RoomMemoryCompactor.FailureCooldown);
        Assert.False(await Try());
        Assert.Equal(2, client.Calls); // cooldown over: try again
    }

    private sealed class CapturingHandler : HttpMessageHandler
    {
        public string? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"id":"x","object":"chat.completion","created":1,"model":"m","choices":[{"index":0,"finish_reason":"stop","message":{"role":"assistant","content":"ok"}}],"usage":{"prompt_tokens":1,"completion_tokens":1,"total_tokens":2}}""",
                    System.Text.Encoding.UTF8,
                    "application/json"),
            };
        }
    }

    private static (IChatClient Client, CapturingHandler Handler) RealOpenAiClient()
    {
        var handler = new CapturingHandler();
        var options = new OpenAIClientOptions
        {
            Endpoint = new Uri("http://127.0.0.1:1/v1"),
            Transport = new HttpClientPipelineTransport(new HttpClient(handler)),
        };
        var openAi = new OpenAIClient(new System.ClientModel.ApiKeyCredential("none"), options);
        return (openAi.GetChatClient("m").AsIChatClient(), handler);
    }

    [Fact]
    public async Task NoThinkingClientAsksTheServerNotToReason()
    {
        var (inner, handler) = RealOpenAiClient();
        using var client = new NoThinkingChatClient(inner);

        await client.GetResponseAsync([new Microsoft.Extensions.AI.ChatMessage(ChatRole.User, "hi")]);

        Assert.Contains("\"chat_template_kwargs\"", handler.Body);
        Assert.Contains("\"enable_thinking\":false", handler.Body);
    }

    [Fact]
    public async Task WithoutTheWrapperTheRequestIsUntouched()
    {
        var (inner, handler) = RealOpenAiClient();

        await inner.GetResponseAsync([new Microsoft.Extensions.AI.ChatMessage(ChatRole.User, "hi")]);

        Assert.DoesNotContain("chat_template_kwargs", handler.Body);
    }
}

public class DoctorMemoryFreshnessTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(7 * 60, 40, true)]    // refreshed 7 h ago, 40 messages waiting: stale
    [InlineData(5 * 60, 40, false)]   // refreshed 5 h ago: still fresh enough
    [InlineData(7 * 60, 5, false)]    // old summary but nothing waiting to be folded in
    public void StaleOnlyWhenOldAndWorkIsWaiting(int minutesSinceUpdate, int waiting, bool expected) =>
        Assert.Equal(expected, SystemDoctor.IsMemoryStale(Now.AddMinutes(-minutesSinceUpdate), waiting, Now));

    [Fact]
    public void NeverRefreshedWithABacklogIsStale() =>
        Assert.True(SystemDoctor.IsMemoryStale(null, 40, Now));
}
