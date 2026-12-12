using System.ClientModel.Primitives;
using Microsoft.Extensions.AI;
using ChatCompletionOptions = OpenAI.Chat.ChatCompletionOptions;

namespace Asterly.Api.Agents;

/// <summary>
/// Asks a vLLM / llama.cpp server to skip the reasoning phase (<c>chat_template_kwargs.enable_thinking = false</c>).
/// Used for housekeeping calls such as room memory compaction, where reasoning only adds latency (a 4k-token summary
/// took 24.5 s with reasoning and 10.3 s without on the internal vLLM). Only wrap clients of servers that accept the
/// field: api.openai.com rejects unknown request arguments.
/// </summary>
internal sealed class NoThinkingChatClient(IChatClient inner) : DelegatingChatClient(inner)
{
    private static readonly BinaryData ThinkingOff = BinaryData.FromString("""{"enable_thinking":false}""");

    public override Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default) =>
        base.GetResponseAsync(messages, WithThinkingOff(options), cancellationToken);

    public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default) =>
        base.GetStreamingResponseAsync(messages, WithThinkingOff(options), cancellationToken);

    private static ChatOptions WithThinkingOff(ChatOptions? options)
    {
        var clone = options?.Clone() ?? new ChatOptions();
        var previous = clone.RawRepresentationFactory;
        clone.RawRepresentationFactory = client =>
        {
            var raw = previous?.Invoke(client) as ChatCompletionOptions ?? new ChatCompletionOptions();
#pragma warning disable SCME0001 // JsonPatch is the supported way to add a field the typed options do not model.
            raw.Patch.Set("$.chat_template_kwargs"u8, ThinkingOff);
#pragma warning restore SCME0001
            return raw;
        };
        return clone;
    }
}
