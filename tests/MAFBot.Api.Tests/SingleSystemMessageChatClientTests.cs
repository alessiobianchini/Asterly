using MAFBot.Api.Agents;
using Microsoft.Extensions.AI;

namespace MAFBot.Api.Tests;

public class SingleSystemMessageChatClientTests
{
    private sealed class CapturingClient : IChatClient
    {
        public List<ChatMessage> Seen { get; private set; } = [];

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Seen = messages.ToList();
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Seen = messages.ToList();
            await Task.CompletedTask;
            yield return new ChatResponseUpdate(ChatRole.Assistant, "ok");
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }

    private static readonly ChatMessage[] Conversation =
    [
        new(ChatRole.System, "guidelines"),
        new(ChatRole.System, "memory"),
        new(ChatRole.User, "hi"),
        new(ChatRole.Assistant, "hello"),
        new(ChatRole.System, "late note"),
        new(ChatRole.User, "again")
    ];

    [Fact]
    public async Task MergesAllSystemMessagesIntoOneLeadingMessage()
    {
        var inner = new CapturingClient();
        using var client = new SingleSystemMessageChatClient(inner);

        await client.GetResponseAsync(Conversation);

        Assert.Equal(
            [ChatRole.System, ChatRole.User, ChatRole.Assistant, ChatRole.User],
            inner.Seen.Select(m => m.Role).ToArray());
        Assert.Equal("guidelines\n\nmemory\n\nlate note", inner.Seen[0].Text);
        Assert.Equal(["hi", "hello", "again"], inner.Seen.Skip(1).Select(m => m.Text).ToArray());
    }

    [Fact]
    public async Task StreamingRequestsAreMergedToo()
    {
        var inner = new CapturingClient();
        using var client = new SingleSystemMessageChatClient(inner);

        await foreach (var _ in client.GetStreamingResponseAsync(Conversation)) { }

        Assert.Single(inner.Seen, m => m.Role == ChatRole.System);
        Assert.Equal(ChatRole.System, inner.Seen[0].Role);
    }

    [Fact]
    public async Task ConversationWithoutSystemMessagesIsUntouched()
    {
        var inner = new CapturingClient();
        using var client = new SingleSystemMessageChatClient(inner);
        var messages = new[] { new ChatMessage(ChatRole.User, "hi") };

        await client.GetResponseAsync(messages);

        Assert.Equal(["hi"], inner.Seen.Select(m => m.Text).ToArray());
    }
}
