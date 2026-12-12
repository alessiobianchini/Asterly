using System.Text;
using System.Text.RegularExpressions;
using Asterly.Api.Agents;
using Asterly.Api.Data;
using Microsoft.Extensions.AI;
using DataChatMessage = Asterly.Api.Data.ChatMessage;
using MeaiChatMessage = Microsoft.Extensions.AI.ChatMessage;

namespace Asterly.Api.Orchestration;

/// <summary>
/// Selects the next bot to speak in a group chat via explicit @mentions or an LLM-backed orchestrator prompt.
/// </summary>
public sealed class SpeakerSelector(ILlmClientFactory clientFactory)
{
    private const string DoneToken = "DONE";

    /// <summary>
    /// Extracts the earliest @mentioned bot from a message (case-insensitive), or returns null if none match.
    /// </summary>
    public BotDefinition? ExtractMentionedBot(string userMessage, IReadOnlyList<BotDefinition> bots) =>
        ExtractMentionedBots(userMessage, bots).FirstOrDefault();

    /// <summary>
    /// Extracts all distinct @mentioned bots from a message ordered by their first appearance.
    /// </summary>
    public IReadOnlyList<BotDefinition> ExtractMentionedBots(string message, IReadOnlyList<BotDefinition> bots)
    {
        if (string.IsNullOrWhiteSpace(message) || bots.Count == 0)
        {
            return [];
        }

        var matches = new List<(int Index, int NameLength, BotDefinition Bot)>();

        foreach (var bot in bots)
        {
            if (string.IsNullOrWhiteSpace(bot.Name))
            {
                continue;
            }

            var token = "@" + bot.Name;
            var index = 0;
            while ((index = message.IndexOf(token, index, StringComparison.OrdinalIgnoreCase)) >= 0)
            {
                var beforeOk = index == 0 || !char.IsLetterOrDigit(message[index - 1]);
                var afterIndex = index + token.Length;
                var afterOk = afterIndex >= message.Length || !char.IsLetterOrDigit(message[afterIndex]);
                if (beforeOk && afterOk)
                {
                    matches.Add((index, bot.Name.Length, bot));
                    break;
                }

                index += token.Length;
            }
        }

        return matches
            .OrderBy(m => m.Index)
            .ThenByDescending(m => m.NameLength)
            .Select(m => m.Bot)
            .ToList();
    }

    /// <summary>
    /// Asks the orchestrator LLM to pick the next bot to speak, returning null on DONE or malformed output.
    /// </summary>
    public async Task<BotDefinition?> SelectNextBotAsync(
        IReadOnlyList<BotDefinition> bots,
        IReadOnlyList<DataChatMessage> history,
        LlmEndpoint endpoint,
        CancellationToken ct,
        string? memorySummary = null,
        RunTokenMeter? tokenMeter = null,
        LlmCallPolicy? llmPolicy = null)
    {
        if (bots.Count == 0 || (history.Count > 0 && IsAssistantClosure(history[^1])))
        {
            return null;
        }

        var client = clientFactory.CreateClient(endpoint);
        var prompt = BuildSelectorPrompt(bots, history, memorySummary);

        var messages = new List<MeaiChatMessage>
        {
            new(ChatRole.System, prompt),
            new(ChatRole.User, "Select the next speaker or reply DONE.")
        };

        // No tools and no side effects: transient failures are retried under the run's policy.
        var response = await LlmResilience.GetResponseWithRetryAsync(client, messages, endpoint.Name, llmPolicy ?? LlmCallPolicy.Default, ct);
        var rawText = response.Text ?? string.Empty;
        tokenMeter?.Add(
            RunTokenMeter.ProviderTokens(response.Usage),
            messages.Sum(m => (long)(m.Text?.Length ?? 0)) + rawText.Length,
            endpoint.Name);

        var selected = ParseSelection(rawText, bots);
        if (selected is null &&
            history.Count > 0 &&
            string.Equals(history[^1].Role, "user", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(rawText.Trim().Trim('`', '*', '_', '"', '\'', ' '), DoneToken, StringComparison.OrdinalIgnoreCase))
        {
            return bots[0];
        }

        return selected;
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

    // ponytail: keyword heuristic on short bot replies; the LLM prompt rule covers anything subtler.
    private static readonly Regex ClosureRegex = new(
        @"^\W*(done|chiuso|concluso|silenzio|niente (altro |più )?da aggiungere|nulla (altro |più )?da aggiungere|nothing (more |else )?to add)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// True when a bot's message is a short, mention-free, question-free closure such as "Done." or "Chiuso".
    /// </summary>
    internal static bool IsAssistantClosure(DataChatMessage message) =>
        string.Equals(message.Role, "assistant", StringComparison.OrdinalIgnoreCase) &&
        message.Content.Length <= 200 &&
        !message.Content.Contains('@') &&
        !message.Content.Contains('?') &&
        ClosureRegex.IsMatch(message.Content);

    internal const int MaxSelectorMemoryChars = 600;

    internal static string BuildSelectorPrompt(
        IReadOnlyList<BotDefinition> bots,
        IReadOnlyList<DataChatMessage> history,
        string? memorySummary = null)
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
        sb.AppendLine("Rules:");
        sb.AppendLine("- If the most recent message is from User, you MUST select one of the Available participants to respond (do NOT reply DONE).");
        sb.AppendLine("- If the most recent message is from a bot, contains no @mention and no open question, and signals closure or silence (e.g. 'Done', 'Chiuso', 'Silenzio', 'Niente da aggiungere'), reply DONE.");
        sb.AppendLine("- Encourage real enterprise team collaboration (SDLC):");
        sb.AppendLine("  1. ProductOwner / PO: when a new feature, issue, or prioritization request arrives from User and no PO has framed scope/acceptance criteria yet, select ProductOwner/PO first (if available). Also let ProductOwner/PO sign off before DONE on multi-step deliveries.");
        sb.AppendLine("  2. Architect / Developer: design and implement the change.");
        sb.AppendLine("  3. QAEngineer / Tester: whenever code, a fix, or a PR is implemented, ALWAYS select QAEngineer/Tester (if available) to verify tests, build, and edge cases BEFORE Critic/DevOpsEngineer or DONE.");
        sb.AppendLine("  4. SecurityEngineer / Critic / DevOpsEngineer: review security, code quality, and CI/PR merge.");
        sb.AppendLine("- Avoid ping-pong between the same two bots when another specialist (especially QAEngineer/Tester or ProductOwner/PO) has not yet weighed in.");
        sb.AppendLine("- NEVER reply DONE if the most recent bot message indicates work is still in progress (e.g. 'Proceeding with...', 'Let me read...', 'Next...') or just completed an implementation step that has not yet been reviewed/tested by QAEngineer/Tester, Architect, or Critic. Pick the next teammate so the team continues autonomously without waiting for the user.");
        sb.AppendLine($"- NEVER reply DONE when the most recent bot message contains \"{GroupChatOrchestrator.UnverifiedClaimMarker}\": the platform found a completion claim (tests/build passing, push, merge, created item) without a matching successful tool run. Select QAEngineer/Tester (or the bot that made the claim) to run the verification and report the observed output.");
        sb.AppendLine("- Otherwise, reply ONLY with the exact bot name to speak next, or DONE only when the user's request is truly complete.");
        if (!string.IsNullOrWhiteSpace(memorySummary))
        {
            // Truncate first, wrap second: cutting the wrapped block would delete the closing tag and reopen it.
            var excerpt = memorySummary.Length > MaxSelectorMemoryChars ? memorySummary[..MaxSelectorMemoryChars] + "..." : memorySummary;
            sb.AppendLine(UntrustedContent.Block(
                "memory", "Room memory (earlier context, excerpt, summarized by a model from bot messages)", excerpt));
        }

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
