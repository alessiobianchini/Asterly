using Microsoft.Extensions.AI;

namespace Asterly.Api.Agents;

/// <summary>
/// Folds every <see cref="ChatRole.System"/> message, and <see cref="ChatOptions.Instructions"/> (which the OpenAI
/// adapter turns into one more system message placed first), into one leading system message.
/// Several OpenAI-compatible servers (vLLM and llama.cpp serving Qwen, Llama or Mistral chat templates)
/// reject a system message that is not first, answering HTTP 400 "System message must be at the beginning".
/// </summary>
internal sealed class SingleSystemMessageChatClient(IChatClient inner) : DelegatingChatClient(inner)
{
    public override Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        (messages, options) = Consolidate(messages, options);
        return base.GetResponseAsync(messages, options, cancellationToken);
    }

    public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        (messages, options) = Consolidate(messages, options);
        return base.GetStreamingResponseAsync(messages, options, cancellationToken);
    }

    internal static (IList<ChatMessage> Messages, ChatOptions? Options) Consolidate(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options)
    {
        var all = messages as IList<ChatMessage> ?? messages.ToList();
        var systemMessages = all.Where(m => m.Role == ChatRole.System).ToList();
        var hasInstructions = !string.IsNullOrWhiteSpace(options?.Instructions);

        // Already valid: nothing to merge, or exactly one system message at the very start and no instructions.
        if (systemMessages.Count == 0 ||
            (systemMessages.Count == 1 && all[0].Role == ChatRole.System && !hasInstructions))
        {
            return (all, options);
        }

        var texts = new List<string>();
        if (hasInstructions)
        {
            texts.Add(options!.Instructions!);
        }

        texts.AddRange(systemMessages.Select(m => m.Text).Where(t => !string.IsNullOrWhiteSpace(t)));

        var result = new List<ChatMessage>(all.Count - systemMessages.Count + 1);
        if (texts.Count > 0)
        {
            result.Add(new ChatMessage(ChatRole.System, string.Join("\n\n", texts)));
        }

        result.AddRange(all.Where(m => m.Role != ChatRole.System));

        if (hasInstructions)
        {
            options = options!.Clone();
            options.Instructions = null;
        }

        return (result, options);
    }
}
