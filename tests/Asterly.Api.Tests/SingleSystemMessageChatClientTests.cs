using Asterly.Api.Agents;
using Microsoft.Extensions.AI;

namespace Asterly.Api.Tests;

public class SingleSystemMessageChatClientTests
{
    private sealed class CapturingClient : IChatClient
    {
        public List<ChatMessage> Seen { get; private set; } = [];
        public ChatOptions? SeenOptions { get; private set; }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Seen = messages.ToList();
            SeenOptions = options;
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Seen = messages.ToList();
            SeenOptions = options;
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

    [Fact]
    public async Task OptionsInstructionsAreFoldedIntoTheSingleSystemMessage()
    {
        var inner = new CapturingClient();
        using var client = new SingleSystemMessageChatClient(inner);
        var options = new ChatOptions { Instructions = "bot instructions", Temperature = 0.2f };

        await client.GetResponseAsync(Conversation, options);

        Assert.Null(inner.SeenOptions!.Instructions);
        Assert.Equal(0.2f, inner.SeenOptions.Temperature);
        Assert.Equal("bot instructions\n\nguidelines\n\nmemory\n\nlate note", inner.Seen[0].Text);
        Assert.Single(inner.Seen, m => m.Role == ChatRole.System);
        Assert.Equal("bot instructions", options.Instructions); // caller's options are not mutated
    }

    [Fact]
    public async Task InstructionsAreLeftAloneWhenThereIsNoSystemMessage()
    {
        var inner = new CapturingClient();
        using var client = new SingleSystemMessageChatClient(inner);
        var options = new ChatOptions { Instructions = "only instructions" };

        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")], options);

        Assert.Equal("only instructions", inner.SeenOptions!.Instructions);
        Assert.Single(inner.Seen);
    }
}
