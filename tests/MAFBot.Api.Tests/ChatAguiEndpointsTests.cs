using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using MAFBot.Api.Agents;
using MAFBot.Api.Data;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace MAFBot.Api.Tests;

public class ChatAguiEndpointsTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task PostChat_ValidRoom_StreamsAguiSseEventsAndSupportsCors()
    {
        var chatClient = new ScriptedChatClient(
            selectorResponses: ["DONE"],
            botResponses: new Dictionary<string, Queue<string>>
            {
                ["Researcher"] = new(["Hello ", "from Researcher!"])
            });

        await using var fixture = new AguiTestFixture(chatClient);
        using var client = fixture.CreateClient();

        var rooms = await client.GetFromJsonAsync<List<RoomDto>>("/api/rooms", JsonOptions);
        Assert.NotNull(rooms);
        var room = Assert.Single(rooms);
        var researcher = Assert.Single(room.Bots, b => b.Name == "Researcher");

        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/rooms/{room.Id}/chat")
        {
            Content = JsonContent.Create(new { message = "@Researcher please introduce yourself" })
        };
        request.Headers.Add("Origin", "http://localhost:5173");

        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        Assert.True(response.Headers.TryGetValues("Access-Control-Allow-Origin", out var corsValues));
        Assert.Contains("http://localhost:5173", corsValues);

        var events = await ReadAllSseEventsAsync(response);

        var runStarted = Assert.Single(events, e => e.GetProperty("type").GetString() == "RUN_STARTED");
        var threadId = runStarted.GetProperty("threadId").GetGuid();
        var runId = runStarted.GetProperty("runId").GetGuid();
        Assert.Equal(room.Id, threadId);
        Assert.NotEqual(Guid.Empty, runId);

        var msgStart = Assert.Single(events, e => e.GetProperty("type").GetString() == "TEXT_MESSAGE_START");
        var messageId = msgStart.GetProperty("messageId").GetGuid();
        Assert.Equal("assistant", msgStart.GetProperty("role").GetString());
        Assert.Equal(researcher.Id, msgStart.GetProperty("botId").GetGuid());
        Assert.Equal("Researcher", msgStart.GetProperty("botName").GetString());
        Assert.False(string.IsNullOrWhiteSpace(msgStart.GetProperty("avatarIcon").GetString()));
        Assert.False(string.IsNullOrWhiteSpace(msgStart.GetProperty("avatarColor").GetString()));

        var deltas = events
            .Where(e => e.GetProperty("type").GetString() == "TEXT_MESSAGE_CONTENT")
            .ToList();
        Assert.Equal(2, deltas.Count);
        Assert.All(deltas, d => Assert.Equal(messageId, d.GetProperty("messageId").GetGuid()));
        Assert.Equal("Hello from Researcher!", string.Concat(deltas.Select(d => d.GetProperty("delta").GetString())));

        var msgEnd = Assert.Single(events, e => e.GetProperty("type").GetString() == "TEXT_MESSAGE_END");
        Assert.Equal(messageId, msgEnd.GetProperty("messageId").GetGuid());

        var runFinished = Assert.Single(events, e => e.GetProperty("type").GetString() == "RUN_FINISHED");
        Assert.Equal(room.Id, runFinished.GetProperty("threadId").GetGuid());
        Assert.Equal(runId, runFinished.GetProperty("runId").GetGuid());
        Assert.Equal("Orchestrator finished", runFinished.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task PostChat_WhenLlmFails_StreamsRunErrorEvent()
    {
        await using var fixture = new AguiTestFixture(new ThrowingChatClient());
        using var client = fixture.CreateClient();

        var rooms = await client.GetFromJsonAsync<List<RoomDto>>("/api/rooms", JsonOptions);
        Assert.NotNull(rooms);
        var room = Assert.Single(rooms);

        using var response = await client.PostAsJsonAsync($"/api/rooms/{room.Id}/chat", new
        {
            message = "@Researcher trigger failure"
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);

        var events = await ReadAllSseEventsAsync(response);
        var runError = Assert.Single(events, e => e.GetProperty("type").GetString() == "RUN_ERROR");
        Assert.Contains("LLM endpoint unavailable", runError.GetProperty("message").GetString());
    }

    [Fact]
    public async Task PostChat_EmptyMessage_ReturnsBadRequest()
    {
        await using var fixture = new AguiTestFixture(new ScriptedChatClient(["DONE"]));
        using var client = fixture.CreateClient();

        var rooms = await client.GetFromJsonAsync<List<RoomDto>>("/api/rooms", JsonOptions);
        Assert.NotNull(rooms);
        var room = Assert.Single(rooms);

        using var response = await client.PostAsJsonAsync($"/api/rooms/{room.Id}/chat", new
        {
            message = "   "
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task PostStop_ActiveAndInactiveRun_CancelsStreamAndReturnsCancelledFlag()
    {
        var streamingStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowClient = new SlowStreamingChatClient(streamingStarted);

        await using var fixture = new AguiTestFixture(slowClient);
        using var client = fixture.CreateClient();

        var rooms = await client.GetFromJsonAsync<List<RoomDto>>("/api/rooms", JsonOptions);
        Assert.NotNull(rooms);
        var room = Assert.Single(rooms);

        // No active run yet -> cancelled: false
        var idleStopResp = await client.PostAsync($"/api/rooms/{room.Id}/stop", content: null);
        Assert.Equal(HttpStatusCode.OK, idleStopResp.StatusCode);
        var idleBody = await idleStopResp.Content.ReadFromJsonAsync<StopResponseDto>(JsonOptions);
        Assert.NotNull(idleBody);
        Assert.False(idleBody.Cancelled);

        // Start active run
        using var chatRequest = new HttpRequestMessage(HttpMethod.Post, $"/api/rooms/{room.Id}/chat")
        {
            Content = JsonContent.Create(new { message = "@Researcher take your time" })
        };
        using var chatResponse = await client.SendAsync(chatRequest, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, chatResponse.StatusCode);

        await streamingStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var stopResp = await client.PostAsync($"/api/rooms/{room.Id}/stop", content: null);
        Assert.Equal(HttpStatusCode.OK, stopResp.StatusCode);
        var stopBody = await stopResp.Content.ReadFromJsonAsync<StopResponseDto>(JsonOptions);
        Assert.NotNull(stopBody);
        Assert.True(stopBody.Cancelled);

        var events = await ReadAllSseEventsAsync(chatResponse);
        var runFinished = Assert.Single(events, e => e.GetProperty("type").GetString() == "RUN_FINISHED");
        Assert.Equal("Cancelled", runFinished.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task PostResolveApproval_PendingAndMissing_ResumesStreamOrReturnsNotFound()
    {
        var chatClient = new ScriptedChatClient(
            selectorResponses: ["DONE"],
            botResponses: new Dictionary<string, Queue<string>>
            {
                ["Researcher"] = new(["Proposed critical plan."])
            });

        await using var fixture = new AguiTestFixture(chatClient);
        using var client = fixture.CreateClient();

        // Non-existent approval -> 404 NotFound
        var missingResp = await client.PostAsJsonAsync($"/api/approvals/{Guid.NewGuid()}/resolve", new
        {
            approved = true,
            comment = "ok"
        });
        Assert.Equal(HttpStatusCode.NotFound, missingResp.StatusCode);

        // Configure Researcher to require Always approval
        var rooms = await client.GetFromJsonAsync<List<RoomDto>>("/api/rooms", JsonOptions);
        Assert.NotNull(rooms);
        var room = Assert.Single(rooms);
        var researcher = Assert.Single(room.Bots, b => b.Name == "Researcher");

        var updateBotResp = await client.PutAsJsonAsync($"/api/bots/{researcher.Id}", new
        {
            name = "Researcher",
            approvalPolicy = "Always"
        });
        Assert.Equal(HttpStatusCode.OK, updateBotResp.StatusCode);

        using var chatRequest = new HttpRequestMessage(HttpMethod.Post, $"/api/rooms/{room.Id}/chat")
        {
            Content = JsonContent.Create(new { message = "@Researcher draft plan" })
        };
        using var chatResponse = await client.SendAsync(chatRequest, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, chatResponse.StatusCode);

        await using var stream = await chatResponse.Content.ReadAsStreamAsync();
        using var reader = new StreamReader(stream, Encoding.UTF8);

        var events = new List<JsonElement>();
        Guid? approvalId = null;

        while (await ReadNextSseEventAsync(reader) is { } evt)
        {
            events.Add(evt);
            if (evt.GetProperty("type").GetString() == "CUSTOM" &&
                evt.GetProperty("name").GetString() == "APPROVAL_REQUIRED")
            {
                var value = evt.GetProperty("value");
                approvalId = value.GetProperty("approvalId").GetGuid();
                Assert.Equal(room.Id, value.GetProperty("roomId").GetGuid());
                Assert.Equal(researcher.Id, value.GetProperty("botId").GetGuid());
                Assert.Equal("Researcher", value.GetProperty("botName").GetString());
                Assert.False(string.IsNullOrWhiteSpace(value.GetProperty("title").GetString()));
                break;
            }
        }

        Assert.NotNull(approvalId);

        var resolveResp = await client.PostAsJsonAsync($"/api/approvals/{approvalId}/resolve", new
        {
            approved = true,
            comment = "Approved by integration test"
        });
        Assert.Equal(HttpStatusCode.OK, resolveResp.StatusCode);

        while (await ReadNextSseEventAsync(reader) is { } evt)
        {
            events.Add(evt);
        }

        Assert.Contains(events, e =>
            e.GetProperty("type").GetString() == "CUSTOM" &&
            e.GetProperty("name").GetString() == "ORCHESTRATOR_STATUS" &&
            e.GetProperty("value").GetProperty("status").GetString() == "waiting_approval");

        var msgEnd = Assert.Single(events, e => e.GetProperty("type").GetString() == "TEXT_MESSAGE_END");
        Assert.NotEqual(Guid.Empty, msgEnd.GetProperty("messageId").GetGuid());

        var runFinished = Assert.Single(events, e => e.GetProperty("type").GetString() == "RUN_FINISHED");
        Assert.Equal("Orchestrator finished", runFinished.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task PostChat_ClientDisconnectDuringPendingApproval_PreservesPendingAndResumesOnResolve()
    {
        var chatClient = new ScriptedChatClient(
            selectorResponses: ["DONE"],
            botResponses: new Dictionary<string, Queue<string>>
            {
                ["Researcher"] = new(["Proposed critical plan after refresh."])
            });

        await using var fixture = new AguiTestFixture(chatClient);
        using var client = fixture.CreateClient();

        var rooms = await client.GetFromJsonAsync<List<RoomDto>>("/api/rooms", JsonOptions);
        Assert.NotNull(rooms);
        var room = Assert.Single(rooms);
        var researcher = Assert.Single(room.Bots, b => b.Name == "Researcher");

        var updateBotResp = await client.PutAsJsonAsync($"/api/bots/{researcher.Id}", new
        {
            name = "Researcher",
            approvalPolicy = "Always"
        });
        Assert.Equal(HttpStatusCode.OK, updateBotResp.StatusCode);

        using var sseCts = new CancellationTokenSource();
        Guid? approvalId = null;

        using (var chatRequest = new HttpRequestMessage(HttpMethod.Post, $"/api/rooms/{room.Id}/chat")
        {
            Content = JsonContent.Create(new { message = "@Researcher draft plan" })
        })
        using (var chatResponse = await client.SendAsync(chatRequest, HttpCompletionOption.ResponseHeadersRead, sseCts.Token))
        {
            Assert.Equal(HttpStatusCode.OK, chatResponse.StatusCode);

            await using var stream = await chatResponse.Content.ReadAsStreamAsync(sseCts.Token);
            using var reader = new StreamReader(stream, Encoding.UTF8);

            while (await ReadNextSseEventAsync(reader) is { } evt)
            {
                if (evt.GetProperty("type").GetString() == "CUSTOM" &&
                    evt.GetProperty("name").GetString() == "APPROVAL_REQUIRED")
                {
                    approvalId = evt.GetProperty("value").GetProperty("approvalId").GetGuid();
                    break;
                }
            }

            // Simulate browser refresh / SSE HTTP disconnect while approval is pending.
            sseCts.Cancel();
        }

        Assert.NotNull(approvalId);
        await Task.Delay(100);

        var approvalsBeforeResolve = await client.GetFromJsonAsync<List<ApprovalDto>>(
            $"/api/rooms/{room.Id}/approvals",
            JsonOptions);
        Assert.NotNull(approvalsBeforeResolve);
        var pending = Assert.Single(approvalsBeforeResolve, a => a.Id == approvalId.Value);
        Assert.Equal("Pending", pending.Status);

        var resolveResp = await client.PostAsJsonAsync($"/api/approvals/{approvalId}/resolve", new
        {
            approved = true,
            comment = "Approved after browser refresh"
        });
        Assert.Equal(HttpStatusCode.OK, resolveResp.StatusCode);

        List<ChatMessageDto>? messages = null;
        for (var i = 0; i < 40; i++)
        {
            messages = await client.GetFromJsonAsync<List<ChatMessageDto>>(
                $"/api/rooms/{room.Id}/messages",
                JsonOptions);
            if (messages?.Any(m => m.Role == "assistant" && m.Content == "Proposed critical plan after refresh.") == true)
            {
                break;
            }

            await Task.Delay(50);
        }

        Assert.NotNull(messages);
        Assert.Contains(messages, m =>
            m.Role == "assistant" &&
            m.SenderName == "Researcher" &&
            m.Content == "Proposed critical plan after refresh.");
    }

    private static async Task<List<JsonElement>> ReadAllSseEventsAsync(HttpResponseMessage response)
    {
        await using var stream = await response.Content.ReadAsStreamAsync();
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var events = new List<JsonElement>();

        while (await ReadNextSseEventAsync(reader) is { } evt)
        {
            events.Add(evt);
        }

        return events;
    }

    private static async Task<JsonElement?> ReadNextSseEventAsync(StreamReader reader)
    {
        var dataLines = new List<string>();

        while (true)
        {
            var line = await reader.ReadLineAsync();
            if (line is null)
            {
                if (dataLines.Count == 0)
                {
                    return null;
                }

                break;
            }

            if (line.Length == 0)
            {
                if (dataLines.Count > 0)
                {
                    break;
                }

                continue;
            }

            if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                dataLines.Add(line["data:".Length..].TrimStart());
            }
        }

        var json = string.Join('\n', dataLines);
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    [Fact]
    public async Task DeleteMessages_AlsoResetsRoomMemory()
    {
        await using var fixture = new AguiTestFixture(new ScriptedChatClient(selectorResponses: []));
        using var client = fixture.CreateClient();

        var rooms = await client.GetFromJsonAsync<List<RoomDto>>("/api/rooms", JsonOptions);
        var roomId = Assert.Single(rooms!).Id;

        using (var scope = fixture.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MafBotDbContext>();
            var room = await db.ChatRooms.SingleAsync(r => r.Id == roomId);
            room.MemorySummary = "## Current goal\nOld memory";
            room.CompactedThroughCreatedAt = DateTimeOffset.UtcNow.AddMinutes(-5);
            room.MemoryUpdatedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
        }

        var before = await client.GetFromJsonAsync<JsonElement>($"/api/rooms/{roomId}", JsonOptions);
        Assert.Equal("## Current goal\nOld memory", before.GetProperty("memorySummary").GetString());

        var deleteResp = await client.DeleteAsync($"/api/rooms/{roomId}/messages");
        Assert.Equal(HttpStatusCode.NoContent, deleteResp.StatusCode);

        var after = await client.GetFromJsonAsync<JsonElement>($"/api/rooms/{roomId}", JsonOptions);
        Assert.Equal(string.Empty, after.GetProperty("memorySummary").GetString());
        Assert.Equal(JsonValueKind.Null, after.GetProperty("memoryUpdatedAt").ValueKind);

        using var verifyScope = fixture.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<MafBotDbContext>();
        var cleared = await verifyDb.ChatRooms.AsNoTracking().SingleAsync(r => r.Id == roomId);
        Assert.Null(cleared.CompactedThroughCreatedAt);
    }

    private sealed class AguiTestFixture : IAsyncDisposable
    {
        private readonly string _dbPath;
        private readonly WebApplicationFactory<Program> _factory;

        public AguiTestFixture(IChatClient chatClient)
        {
            _dbPath = Path.Combine(Path.GetTempPath(), $"mafbot-agui-test-{Guid.NewGuid():N}.db");
            _factory = new WebApplicationFactory<Program>()
                .WithWebHostBuilder(builder =>
                {
                    builder.UseSetting("ConnectionStrings:DefaultConnection", $"Data Source={_dbPath}");
                    builder.ConfigureServices(services =>
                    {
                        services.RemoveAll<ILlmClientFactory>();
                        services.AddSingleton<ILlmClientFactory>(new StubLlmClientFactory(chatClient));
                    });
                });
        }

        public HttpClient CreateClient() => _factory.CreateClient();

        public IServiceProvider Services => _factory.Services;

        public async ValueTask DisposeAsync()
        {
            await _factory.DisposeAsync();
            SqliteConnection.ClearAllPools();
            if (File.Exists(_dbPath))
            {
                File.Delete(_dbPath);
            }
        }
    }

    private sealed class StubLlmClientFactory(IChatClient chatClient) : ILlmClientFactory
    {
        public IChatClient CreateClient(LlmEndpoint endpoint) => chatClient;
    }

    private sealed class ScriptedChatClient(
        IEnumerable<string> selectorResponses,
        Dictionary<string, Queue<string>>? botResponses = null) : IChatClient
    {
        private readonly Queue<string> _selectorQueue = new(selectorResponses);
        private readonly Dictionary<string, Queue<string>> _botResponses = botResponses ?? [];

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<Microsoft.Extensions.AI.ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var next = _selectorQueue.Count > 0 ? _selectorQueue.Dequeue() : "DONE";
            return Task.FromResult(new ChatResponse(new Microsoft.Extensions.AI.ChatMessage(ChatRole.Assistant, next)));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<Microsoft.Extensions.AI.ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var botName = ExtractBotName(options?.Instructions);

            if (botName != null && _botResponses.TryGetValue(botName, out var chunks) && chunks.Count > 0)
            {
                while (chunks.Count > 0)
                {
                    yield return new ChatResponseUpdate(ChatRole.Assistant, chunks.Dequeue());
                    await Task.Yield();
                }

                yield break;
            }

            yield return new ChatResponseUpdate(ChatRole.Assistant, "ok");
        }

        private static string? ExtractBotName(string? instructions)
        {
            if (string.IsNullOrWhiteSpace(instructions))
            {
                return null;
            }

            const string prefix = "You are ";
            var idx = instructions.IndexOf(prefix, StringComparison.Ordinal);
            if (idx < 0)
            {
                return null;
            }

            var rest = instructions[(idx + prefix.Length)..];
            var commaOrDot = rest.IndexOfAny(['.', ',']);
            return commaOrDot > 0 ? rest[..commaOrDot].Trim() : rest.Trim();
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class SlowStreamingChatClient(TaskCompletionSource streamingStarted) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<Microsoft.Extensions.AI.ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new ChatResponse(new Microsoft.Extensions.AI.ChatMessage(ChatRole.Assistant, "DONE")));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<Microsoft.Extensions.AI.ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            streamingStarted.TrySetResult();
            await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken);
            yield return new ChatResponseUpdate(ChatRole.Assistant, "never reached");
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class ThrowingChatClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<Microsoft.Extensions.AI.ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("LLM endpoint unavailable");

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<Microsoft.Extensions.AI.ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("LLM endpoint unavailable");

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed record RoomBotSummaryDto(Guid Id, string Name, int DisplayOrder);
    private sealed record RoomDto(Guid Id, string Name, int MaxConsecutiveTurns, IReadOnlyList<RoomBotSummaryDto> Bots);
    private sealed record StopResponseDto(bool Cancelled);
    private sealed record ApprovalDto(Guid Id, string Status);
    private sealed record ChatMessageDto(Guid Id, string Role, string SenderName, string Content);
}
