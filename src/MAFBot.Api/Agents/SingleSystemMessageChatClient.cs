using Microsoft.Extensions.AI;

namespace MAFBot.Api.Agents;

/// <summary>
/// Folds every <see cref="ChatRole.System"/> message into one leading system message.
/// Several OpenAI-compatible servers (vLLM and llama.cpp serving Qwen, Llama or Mistral chat templates)
/// reject a system message that is not first, answering HTTP 400 "System message must be at the beginning".
/// </summary>
internal sealed class SingleSystemMessageChatClient(IChatClient inner) : DelegatingChatClient(inner)
{
    public override Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default) =>
        base.GetResponseAsync(Consolidate(messages), options, cancellationToken);

    public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default) =>
        base.GetStreamingResponseAsync(Consolidate(messages), options, cancellationToken);

    internal static IList<ChatMessage> Consolidate(IEnumerable<ChatMessage> messages)
    {
        var all = messages as IList<ChatMessage> ?? messages.ToList();
        var systemTexts = all
            .Where(m => m.Role == ChatRole.System)
            .Select(m => m.Text)
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .ToList();

        // Already valid: no system message, or exactly one at the very start.
        var systemCount = all.Count(m => m.Role == ChatRole.System);
        if (systemCount == 0 || (systemCount == 1 && all[0].Role == ChatRole.System))
        {
            return all;
        }

        var result = new List<ChatMessage>(all.Count - systemCount + 1);
        if (systemTexts.Count > 0)
        {
            result.Add(new ChatMessage(ChatRole.System, string.Join("\n\n", systemTexts)));
        }

        result.AddRange(all.Where(m => m.Role != ChatRole.System));
        return result;
    }
}
