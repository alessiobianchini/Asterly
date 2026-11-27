using System.Text;
using MAFBot.Api.Agents;
using MAFBot.Api.Data;
using Microsoft.Extensions.AI;
using DataChatMessage = MAFBot.Api.Data.ChatMessage;
using MeaiChatMessage = Microsoft.Extensions.AI.ChatMessage;

namespace MAFBot.Api.Orchestration;

/// <summary>
/// Selects the next bot to speak in a group chat via explicit @mentions or an LLM-backed orchestrator prompt.
/// </summary>
public sealed class SpeakerSelector(ILlmClientFactory clientFactory)
{
    private const string DoneToken = "DONE";

    /// <summary>
    /// Extracts the earliest @mentioned bot from a user message (case-insensitive), or returns null if none match.
    /// </summary>
    public BotDefinition? ExtractMentionedBot(string userMessage, IReadOnlyList<BotDefinition> bots)
    {
        if (string.IsNullOrWhiteSpace(userMessage) || bots.Count == 0)
        {
            return null;
        }

        BotDefinition? bestBot = null;
        var bestIndex = int.MaxValue;

        foreach (var bot in bots)
        {
            if (string.IsNullOrWhiteSpace(bot.Name))
            {
                continue;
            }

            var token = "@" + bot.Name;
            var index = 0;
            while ((index = userMessage.IndexOf(token, index, StringComparison.OrdinalIgnoreCase)) >= 0)
            {
                var beforeOk = index == 0 || !char.IsLetterOrDigit(userMessage[index - 1]);
                var afterIndex = index + token.Length;
                var afterOk = afterIndex >= userMessage.Length || !char.IsLetterOrDigit(userMessage[afterIndex]);
                if (beforeOk && afterOk)
                {
                    if (index < bestIndex || (index == bestIndex && bot.Name.Length > (bestBot?.Name.Length ?? 0)))
                    {
                        bestIndex = index;
                        bestBot = bot;
                    }
                    break;
                }

                index += token.Length;
            }
        }

        return bestBot;
    }

    /// <summary>
    /// Asks the orchestrator LLM to pick the next bot to speak, returning null on DONE or malformed output.
    /// </summary>
    public async Task<BotDefinition?> SelectNextBotAsync(
        IReadOnlyList<BotDefinition> bots,
        IReadOnlyList<DataChatMessage> history,
        LlmEndpoint endpoint,
        CancellationToken ct)
    {
        if (bots.Count == 0)
        {
            return null;
        }

        var client = clientFactory.CreateClient(endpoint);
        var prompt = BuildSelectorPrompt(bots, history);

        var messages = new List<MeaiChatMessage>
        {
            new(ChatRole.System, prompt),
            new(ChatRole.User, "Select the next speaker or reply DONE.")
        };

        var response = await client.GetResponseAsync(messages, cancellationToken: ct);
        var rawText = response.Text ?? string.Empty;

        return ParseSelection(rawText, bots);
    }

    internal static BotDefinition? ParseSelection(string rawText, IReadOnlyList<BotDefinition> bots)
    {
        if (string.IsNullOrWhiteSpace(rawText))
        {
            return null;
        }

        // Strip common markdown wrappers, quotes, whitespace, and leading '@'.
        var cleaned = rawText
            .Trim()
            .Trim('`', '*', '_', '"', '\'', ' ')
            .TrimStart('@')
            .Trim();

        if (string.IsNullOrWhiteSpace(cleaned) ||
            string.Equals(cleaned, DoneToken, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return bots.FirstOrDefault(b =>
            string.Equals(b.Name, cleaned, StringComparison.OrdinalIgnoreCase));
    }

    private static string BuildSelectorPrompt(
        IReadOnlyList<BotDefinition> bots,
        IReadOnlyList<DataChatMessage> history)
    {
        var sb = new StringBuilder();
        sb.AppendLine("You are the group chat speaker orchestrator.");
        sb.AppendLine("Available participants:");
        foreach (var bot in bots)
        {
            sb.Append("- ").Append(bot.Name);
            if (!string.IsNullOrWhiteSpace(bot.RoleDescription))
            {
                sb.Append(": ").Append(bot.RoleDescription);
            }
            sb.AppendLine();
        }

        sb.AppendLine();
        sb.AppendLine("Recent conversation:");
        foreach (var msg in history.TakeLast(15))
        {
            sb.Append('[').Append(msg.SenderName).Append("]: ").AppendLine(msg.Content);
        }

        sb.AppendLine();
        sb.AppendLine("Reply with ONLY the exact name of the next participant who should speak, or DONE if the round is complete.");
        return sb.ToString();
    }
}
