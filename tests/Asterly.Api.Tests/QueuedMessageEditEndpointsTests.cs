using Asterly.Api.Orchestration;
using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Asterly.Api.Agents;
using Asterly.Api.Data;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Asterly.Api.Tests;

/// <summary>
/// Issue 553: a message that is queued but not yet read by the run must be editable and deletable.
/// Everything here is asserted through HTTP so the suite stays compilable before the endpoints exist;
/// the waits are signal-based (turn started / turn recorded), never time-based.
/// </summary>
public class QueuedMessageEditEndpointsTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private const int MaxLength = Asterly.Api.Endpoints.ChatAguiEndpoints.MaxMessageLength;

    // ---- A1: the edited text is what the bots actually read (reference identity, not just the DB row) ------------

    [Fact]
    public async Task Edit_QueuedMessage_TheBotsReadTheNewText()
    {
        var chatClient = new QueuedTurnChatClient();
        await using var fixture = new Fixture(chatClient);
        using var client = fixture.CreateClient();
        var room = await SingleRoomAsync(client);

        using var first = await StartRunAsync(client, room.Id);
        await chatClient.FirstTurnStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var queuedId = await QueueMessageAsync(client, room.Id, "ORIGINAL QUEUED TEXT");

        var edit = await EditAsync(client, room.Id, queuedId, "EDITED QUEUED TEXT", "ORIGINAL QUEUED TEXT");
        AssertSuccess(edit.Status, edit.Body);

        chatClient.ReleaseFirstTurn.TrySetResult();
        await ReadAllSseEventsAsync(first);

        var prompt = string.Join("\n", chatClient.StreamingCalls.Skip(1).SelectMany(c => c));
        Assert.Contains("EDITED QUEUED TEXT", prompt);
        Assert.DoesNotContain("ORIGINAL QUEUED TEXT", prompt);

        await client.PostAsync($"/api/rooms/{room.Id}/stop", content: null);
    }

    // ---- A2: once the run has taken the message the edit is refused, and the stored text is untouched -----------

    [Fact]
    public async Task Edit_AfterTheRunReadIt_ConflictsAndKeepsTheStoredText()
    {
        var chatClient = new QueuedTurnChatClient();
        await using var fixture = new Fixture(chatClient);
        using var client = fixture.CreateClient();
        var room = await SingleRoomAsync(client);

        using var first = await StartRunAsync(client, room.Id);
        await chatClient.FirstTurnStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var queuedId = await QueueMessageAsync(client, room.Id, "ALREADY READ TEXT");
        chatClient.ReleaseFirstTurn.TrySetResult();
        await ReadAllSseEventsAsync(first);

        var edit = await EditAsync(client, room.Id, queuedId, "TOO LATE", "ALREADY READ TEXT");
        Assert.Equal(HttpStatusCode.Conflict, edit.Status);
        // Machine-readable, so the UI never has to match on prose. Not "changed": the text was never raced.
        AssertReason(edit.Body, "already-read", "not-queued");

        Assert.Equal("ALREADY READ TEXT", await StoredContentAsync(client, room.Id, queuedId));

        await client.PostAsync($"/api/rooms/{room.Id}/stop", content: null);
    }

    // ---- A3: lost-update guard (Critic finding #1) ---------------------------------------------------------------

    [Fact]
    public async Task Edit_WithStaleExpectedContent_ConflictsAsChangedAndLeavesTheQueueAlone()
    {
        var chatClient = new QueuedTurnChatClient();
        await using var fixture = new Fixture(chatClient);
        using var client = fixture.CreateClient();
        var room = await SingleRoomAsync(client);

        using var first = await StartRunAsync(client, room.Id);
        await chatClient.FirstTurnStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var queuedId = await QueueMessageAsync(client, room.Id, "SHARED TEXT");

        // A second tab that loaded the old text must not overwrite the first one silently.
        var edit = await EditAsync(client, room.Id, queuedId, "WRITTEN BY TAB 2", "TEXT FROM A STALE TAB");
        Assert.Equal(HttpStatusCode.Conflict, edit.Status);
        AssertReason(edit.Body, "changed");
        Assert.Equal("SHARED TEXT", await StoredContentAsync(client, room.Id, queuedId));

        chatClient.ReleaseFirstTurn.TrySetResult();
        await ReadAllSseEventsAsync(first);
        var prompt = string.Join("\n", chatClient.StreamingCalls.Skip(1).SelectMany(c => c));
        Assert.Contains("SHARED TEXT", prompt);
        Assert.DoesNotContain("WRITTEN BY TAB 2", prompt);

        await client.PostAsync($"/api/rooms/{room.Id}/stop", content: null);
    }

    // ---- A4: a deleted queued message must never come back, not even as "not delivered" ------------------------

    [Fact]
    public async Task Delete_QueuedMessage_TheBotsNeverSeeItAndItIsNotReportedAsUnread()
    {
        var chatClient = new QueuedTurnChatClient();
        await using var fixture = new Fixture(chatClient);
        using var client = fixture.CreateClient();
        var room = await SingleRoomAsync(client);

        using var first = await StartRunAsync(client, room.Id);
        await chatClient.FirstTurnStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var doomedId = await QueueMessageAsync(client, room.Id, "DOOMED TEXT");
        await QueueMessageAsync(client, room.Id, "KEPT TEXT");

        var remove = await DeleteAsync(client, room.Id, doomedId);
        AssertSuccess(remove.Status, remove.Body);

        chatClient.ReleaseFirstTurn.TrySetResult();
        var events = await ReadAllSseEventsAsync(first);

        var prompt = string.Join("\n", chatClient.StreamingCalls.Skip(1).SelectMany(c => c));
        Assert.DoesNotContain("DOOMED TEXT", prompt);
        Assert.Contains("KEPT TEXT", prompt);

        // The #392 "not delivered / Resend" control must not resurrect deleted text.
        foreach (var finished in events.Where(e => e.TryGetProperty("unreadQueuedMessageIds", out _)))
        {
            Assert.DoesNotContain(finished.GetProperty("unreadQueuedMessageIds").EnumerateArray(),
                id => id.GetGuid() == doomedId);
        }

        var history = await client.GetFromJsonAsync<List<JsonElement>>($"/api/rooms/{room.Id}/messages", JsonOptions);
        Assert.DoesNotContain(history!, m => m.GetProperty("id").GetGuid() == doomedId);

        await client.PostAsync($"/api/rooms/{room.Id}/stop", content: null);
    }

    // ---- A5: an edit must not reorder the queue (in-place update, not remove+append) ---------------------------

    [Fact]
    public async Task Edit_KeepsTheQueueOrder()
    {
        var chatClient = new QueuedTurnChatClient();
        await using var fixture = new Fixture(chatClient);
        using var client = fixture.CreateClient();
        var room = await SingleRoomAsync(client);

        using var first = await StartRunAsync(client, room.Id);
        await chatClient.FirstTurnStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var firstId = await QueueMessageAsync(client, room.Id, "FIRST ORIGINAL");
        await QueueMessageAsync(client, room.Id, "SECOND MESSAGE");

        var edit = await EditAsync(client, room.Id, firstId, "FIRST EDITED", "FIRST ORIGINAL");
        AssertSuccess(edit.Status, edit.Body);

        chatClient.ReleaseFirstTurn.TrySetResult();
        await ReadAllSseEventsAsync(first);

        var prompt = string.Join("\n", chatClient.StreamingCalls.Skip(1).SelectMany(c => c));
        var editedAt = prompt.IndexOf("FIRST EDITED", StringComparison.Ordinal);
        var secondAt = prompt.IndexOf("SECOND MESSAGE", StringComparison.Ordinal);
        Assert.True(editedAt >= 0, "the edited text must reach the run");
        Assert.True(secondAt > editedAt, "editing must not move a message behind a later one");

        await client.PostAsync($"/api/rooms/{room.Id}/stop", content: null);
    }

    // ---- A6: validation boundaries, identical to the POST /chat rules (#294) -----------------------------------

    [Theory]
    [InlineData("")]
    [InlineData("   \n  ")]
    public async Task Edit_BlankOrMissingContent_ReturnsBadRequest(string content)
    {
        var chatClient = new QueuedTurnChatClient();
        await using var fixture = new Fixture(chatClient);
        using var client = fixture.CreateClient();
        var room = await SingleRoomAsync(client);

        using var first = await StartRunAsync(client, room.Id);
        await chatClient.FirstTurnStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var queuedId = await QueueMessageAsync(client, room.Id, "VALID QUEUED TEXT");

        var edit = await EditAsync(client, room.Id, queuedId, content, "VALID QUEUED TEXT");
        Assert.Equal(HttpStatusCode.BadRequest, edit.Status);
        // The queue must survive a rejected edit, so the run still reads the original.
        chatClient.ReleaseFirstTurn.TrySetResult();
        await ReadAllSseEventsAsync(first);
        Assert.Contains("VALID QUEUED TEXT", string.Join("\n", chatClient.StreamingCalls.Skip(1).SelectMany(c => c)));

        await client.PostAsync($"/api/rooms/{room.Id}/stop", content: null);
    }

    [Fact]
    public async Task Edit_ContentAboveTheLimit_ReturnsBadRequestAndKeepsTheStoredText()
    {
        var chatClient = new QueuedTurnChatClient();
        await using var fixture = new Fixture(chatClient);
        using var client = fixture.CreateClient();
        var room = await SingleRoomAsync(client);

        using var first = await StartRunAsync(client, room.Id);
        await chatClient.FirstTurnStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var queuedId = await QueueMessageAsync(client, room.Id, "SHORT TEXT");

        var edit = await EditAsync(client, room.Id, queuedId, new string('a', MaxLength + 1), "SHORT TEXT");
        Assert.Equal(HttpStatusCode.BadRequest, edit.Status);
        Assert.Contains(MaxLength.ToString(), edit.Body.GetProperty("error").GetString());
        Assert.Equal("SHORT TEXT", await StoredContentAsync(client, room.Id, queuedId));

        chatClient.ReleaseFirstTurn.TrySetResult();
        await ReadAllSseEventsAsync(first);
        await client.PostAsync($"/api/rooms/{room.Id}/stop", content: null);
    }

    [Fact]
    public async Task Edit_ContentExactlyAtTheLimit_IsAccepted()
    {
        var chatClient = new QueuedTurnChatClient();
        await using var fixture = new Fixture(chatClient);
        using var client = fixture.CreateClient();
        var room = await SingleRoomAsync(client);

        using var first = await StartRunAsync(client, room.Id);
        await chatClient.FirstTurnStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var queuedId = await QueueMessageAsync(client, room.Id, "SHORT TEXT");

        var edit = await EditAsync(client, room.Id, queuedId, new string('a', MaxLength), "SHORT TEXT");
        AssertSuccess(edit.Status, edit.Body);

        chatClient.ReleaseFirstTurn.TrySetResult();
        await ReadAllSseEventsAsync(first);
        Assert.Contains(new string('a', MaxLength),
            string.Join("\n", chatClient.StreamingCalls.Skip(1).SelectMany(c => c)));

        await client.PostAsync($"/api/rooms/{room.Id}/stop", content: null);
    }

    [Fact]
    public async Task Edit_MultiCodepointContent_IsAcceptedAndReachesTheRunByteForByte()
    {
        const string emoji = "👩‍👩‍👧‍👦 ✅ naïve — ok";
        var chatClient = new QueuedTurnChatClient();
        await using var fixture = new Fixture(chatClient);
        using var client = fixture.CreateClient();
        var room = await SingleRoomAsync(client);

        using var first = await StartRunAsync(client, room.Id);
        await chatClient.FirstTurnStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var queuedId = await QueueMessageAsync(client, room.Id, "PLAIN TEXT");

        var edit = await EditAsync(client, room.Id, queuedId, emoji, "PLAIN TEXT");
        AssertSuccess(edit.Status, edit.Body);
        Assert.Equal(emoji, await StoredContentAsync(client, room.Id, queuedId));

        chatClient.ReleaseFirstTurn.TrySetResult();
        await ReadAllSseEventsAsync(first);
        Assert.Contains(emoji, string.Join("\n", chatClient.StreamingCalls.Skip(1).SelectMany(c => c)));

        await client.PostAsync($"/api/rooms/{room.Id}/stop", content: null);
    }

    // ---- A7 / guards: the 404 half of the contract. These already pass today (no route = 404), so they are
    //      written to pin the *body* too; they must not be read as proof that the routes exist. ----------------

    [Fact]
    public async Task Edit_UnknownRoom_ReturnsNotFoundWithRoomError()
    {
        await using var fixture = new Fixture(new QueuedTurnChatClient());
        using var client = fixture.CreateClient();

        var edit = await EditAsync(client, Guid.NewGuid(), Guid.NewGuid(), "text", "old");
        Assert.Equal(HttpStatusCode.NotFound, edit.Status);
        // "Not found." from routing means the endpoint is missing; the endpoint must say which thing was not found.
        Assert.Contains("room", edit.Body.GetProperty("error").GetString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Edit_MessageOfAnotherRoomInARealRoom_ReturnsNotFound()
    {
        await using var fixture = new Fixture(new QueuedTurnChatClient());
        using var client = fixture.CreateClient();
        var room = await SingleRoomAsync(client);

        // The room exists, the message id does not belong to it: /chat only checks room existence, so this
        // boundary is untested surface today.
        var edit = await EditAsync(client, room.Id, Guid.NewGuid(), "text", "old");
        Assert.Equal(HttpStatusCode.NotFound, edit.Status);
        Assert.Contains("message", edit.Body.GetProperty("error").GetString(), StringComparison.OrdinalIgnoreCase);

        var remove = await DeleteAsync(client, room.Id, Guid.NewGuid());
        Assert.Equal(HttpStatusCode.NotFound, remove.Status);
        Assert.Contains("message", remove.Body.GetProperty("error").GetString(), StringComparison.OrdinalIgnoreCase);
    }

    // ---- A9: audit trail for rewritten queued text. Action name follows the existing dot-style convention
    //      ("room.automation_changed", "room.instructions_changed"), see RoomsEndpoints.cs:222 and :816. -------------

    [Fact]
    public async Task Edit_QueuedMessage_IsAudited()
    {
        var chatClient = new QueuedTurnChatClient();
        await using var fixture = new Fixture(chatClient);
        using var client = fixture.CreateClient();
        var room = await SingleRoomAsync(client);

        using var first = await StartRunAsync(client, room.Id);
        await chatClient.FirstTurnStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var queuedId = await QueueMessageAsync(client, room.Id, "AUDIT ME");
        AssertSuccess((await EditAsync(client, room.Id, queuedId, "EDITED FOR AUDIT", "AUDIT ME")).Status, default);

        chatClient.ReleaseFirstTurn.TrySetResult();
        await ReadAllSseEventsAsync(first);

        var entries = await client.GetFromJsonAsync<List<JsonElement>>("/api/audit", JsonOptions);
        var edit = Assert.Single(entries!, e => e.GetProperty("action").GetString() == "chat.queued_message_edited");
        Assert.Equal(room.Id, edit.GetProperty("chatRoomId").GetGuid());
        Assert.Equal(queuedId, Guid.Parse(edit.GetProperty("target").GetString()!));

        await client.PostAsync($"/api/rooms/{room.Id}/stop", content: null);
    }

    [Fact]
    public async Task Delete_QueuedMessage_IsAudited()
    {
        var chatClient = new QueuedTurnChatClient();
        await using var fixture = new Fixture(chatClient);
        using var client = fixture.CreateClient();
        var room = await SingleRoomAsync(client);

        using var first = await StartRunAsync(client, room.Id);
        await chatClient.FirstTurnStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var doomedId = await QueueMessageAsync(client, room.Id, "DELETE ME");
        AssertSuccess((await DeleteAsync(client, room.Id, doomedId)).Status, default);

        chatClient.ReleaseFirstTurn.TrySetResult();
        await ReadAllSseEventsAsync(first);

        var entries = await client.GetFromJsonAsync<List<JsonElement>>("/api/audit", JsonOptions);
        var audit = Assert.Single(entries!, e => e.GetProperty("action").GetString() == "chat.queued_message_deleted");
        Assert.Equal(doomedId, Guid.Parse(audit.GetProperty("target").GetString()!));

        await client.PostAsync($"/api/rooms/{room.Id}/stop", content: null);
    }

    // ---- helpers ----------------------------------------------------------------------------------------------

    private static async Task<RoomDto> SingleRoomAsync(HttpClient client)
    {
        var rooms = await client.GetFromJsonAsync<List<RoomDto>>("/api/rooms", JsonOptions);
        return Assert.Single(rooms!);
    }

    private static async Task<HttpResponseMessage> StartRunAsync(HttpClient client, Guid roomId)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/rooms/{roomId}/chat")
        {
            Content = JsonContent.Create(new { message = "@Researcher take your time" })
        };
        var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return response;
    }

    private static async Task<Guid> QueueMessageAsync(HttpClient client, Guid roomId, string text)
    {
        using var response = await client.PostAsJsonAsync($"/api/rooms/{roomId}/chat", new { message = text });
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(JsonOptions);
        Assert.True(body.GetProperty("queued").GetBoolean());
        return body.GetProperty("messageId").GetGuid();
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body)> EditAsync(
        HttpClient client, Guid roomId, Guid messageId, string content, string? expectedContent)
    {
        using var request = new HttpRequestMessage(HttpMethod.Patch, $"/api/rooms/{roomId}/messages/{messageId}")
        {
            Content = JsonContent.Create(new { content, expectedContent })
        };
        using var response = await client.SendAsync(request);
        return (response.StatusCode, await ReadJsonAsync(response));
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body)> DeleteAsync(
        HttpClient client, Guid roomId, Guid messageId)
    {
        using var response = await client.DeleteAsync($"/api/rooms/{roomId}/messages/{messageId}");
        return (response.StatusCode, await ReadJsonAsync(response));
    }

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        if (string.IsNullOrWhiteSpace(text))
        {
            return default;
        }

        using var doc = JsonDocument.Parse(text);
        return doc.RootElement.Clone();
    }

    private static void AssertSuccess(HttpStatusCode status, JsonElement body)
    {
        // 200 with the new text, or 204: either is fine, anything else is the failure this suite is red about.
        Assert.True(status is HttpStatusCode.OK or HttpStatusCode.NoContent,
            $"expected 200/204, got {(int)status} {status} with body {body.ToString()}");
    }

    private static void AssertReason(JsonElement body, params string[] allowed)
    {
        string? actual;
        if (body.ValueKind == JsonValueKind.Object
            && body.TryGetProperty("reason", out var reason)
            && reason.ValueKind == JsonValueKind.String)
        {
            actual = reason.GetString();
        }
        else
        {
            actual = null;
        }

        Assert.NotNull(actual);
        Assert.Contains(allowed, candidate => string.Equals(candidate, actual, StringComparison.Ordinal));
    }

    private static async Task<string?> StoredContentAsync(HttpClient client, Guid roomId, Guid messageId)
    {
        var history = await client.GetFromJsonAsync<List<JsonElement>>($"/api/rooms/{roomId}/messages", JsonOptions);
        var message = Assert.Single(history!, m => m.GetProperty("id").GetGuid() == messageId);
        return message.GetProperty("content").GetString();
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

        using var doc = JsonDocument.Parse(string.Join('\n', dataLines));
        return doc.RootElement.Clone();
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly string _dbPath;
        private readonly WebApplicationFactory<Program> _factory;

        public Fixture(IChatClient chatClient)
        {
            _dbPath = Path.Combine(Path.GetTempPath(), $"asterly-553-{Guid.NewGuid():N}.db");
            _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("ConnectionStrings:DefaultConnection", $"Data Source={_dbPath}");
                builder.ConfigureServices(services =>
                {
                    services.RemoveAll<ILlmClientFactory>();
                    services.AddSingleton<ILlmClientFactory>(new StubLlmClientFactory(chatClient));
                });
            });
        }

        public HttpClient CreateClient() => _factory.CreateAuthenticatedClient();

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

    /// <summary>First bot turn is gated so a message can be queued while the run is active; every call is recorded.</summary>
    private sealed class QueuedTurnChatClient : IChatClient
    {
        private readonly object _sync = new();
        private TaskCompletionSource _callsChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _selectorCalls;

        public TaskCompletionSource FirstTurnStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseFirstTurn { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<List<string>> StreamingCalls { get; } = [];

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<Microsoft.Extensions.AI.ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var next = Interlocked.Increment(ref _selectorCalls) == 1 ? "Researcher" : "DONE";
            return Task.FromResult(new ChatResponse(new Microsoft.Extensions.AI.ChatMessage(ChatRole.Assistant, next)));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<Microsoft.Extensions.AI.ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var call = messages.Select(m => m.Text).ToList();
            bool isFirst;
            lock (_sync)
            {
                StreamingCalls.Add(call);
                isFirst = StreamingCalls.Count == 1;
                _callsChanged.TrySetResult();
                _callsChanged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            if (isFirst)
            {
                FirstTurnStarted.TrySetResult();
                await ReleaseFirstTurn.Task.WaitAsync(cancellationToken);
            }

            yield return new ChatResponseUpdate(ChatRole.Assistant, "ok");
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed record RoomBotSummaryDto(Guid Id, string Name, int DisplayOrder);
    private sealed record RoomDto(Guid Id, string Name, int MaxConsecutiveTurns, IReadOnlyList<RoomBotSummaryDto> Bots);
}
