using System.Text.RegularExpressions;

namespace Asterly.Api.Orchestration;

// Message-content heuristics of the orchestrator (moved verbatim out of GroupChatOrchestrator.cs by #988): pure
// functions on the text a bot produced, with no access to run state. Speaker-tag stripping, repetitive-turn
// detection and the unverified-tool-claim notice.
public sealed partial class GroupChatOrchestrator
{
    /// <summary>
    /// Removes any leading "[Name]:" / "[ Name ]" speaker tags (colon optional, inner spaces allowed)
    /// for any of <paramref name="botNames"/>, repeatedly.
    /// </summary>
    internal static string StripLeadingSpeakerPrefixes(string content, IEnumerable<string> botNames)
    {
        var names = botNames.Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => Regex.Escape(n.Trim())).ToList();
        if (string.IsNullOrWhiteSpace(content) || names.Count == 0)
        {
            return content;
        }

        var prefixRegex = new Regex(
            $@"^\s*\[\s*(?:{string.Join('|', names)})\s*\]\s*:?\s*",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        var trimmed = content.TrimStart();
        Match match;
        while ((match = prefixRegex.Match(trimmed)).Success)
        {
            trimmed = trimmed[match.Length..];
        }

        return trimmed;
    }

    /// <summary>
    /// True when <paramref name="text"/> is an unterminated "[Na" that may still become a speaker tag.
    /// </summary>
    private static bool IsPossibleSpeakerPrefixStart(string text, IEnumerable<string> botNames)
    {
        if (!text.StartsWith('[') || text.Contains(']'))
        {
            return false;
        }

        var inner = text[1..].Trim();
        return botNames.Any(n => n.StartsWith(inner, StringComparison.OrdinalIgnoreCase));
    }

    internal static bool RecordAndDetectLoop(
        List<(Guid BotId, string NormalizedContent, int ToolCount)> recentTurns,
        Guid botId,
        string content,
        int toolCount)
    {
        const int windowSize = 8;
        var normalized = string.Join(' ',
            content.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            .ToLowerInvariant();

        if (toolCount == 0)
        {
            if (string.IsNullOrEmpty(normalized) &&
                recentTurns.Count > 0 &&
                recentTurns[^1].BotId == botId &&
                recentTurns[^1].ToolCount == 0 &&
                string.IsNullOrEmpty(recentTurns[^1].NormalizedContent))
            {
                return true;
            }

            if (!string.IsNullOrEmpty(normalized))
            {
                var repeatedSameBot = recentTurns.Any(t =>
                    t.BotId == botId &&
                    t.ToolCount == 0 &&
                    string.Equals(t.NormalizedContent, normalized, StringComparison.Ordinal));
                if (repeatedSameBot)
                {
                    return true;
                }
            }
        }

        recentTurns.Add((botId, normalized, toolCount));
        if (recentTurns.Count > windowSize)
        {
            recentTurns.RemoveAt(0);
        }

        // Detect 4-turn A -> B -> A -> B ping-pong without tool calls where at least one bot repeats itself.
        if (recentTurns.Count >= 4)
        {
            var n = recentTurns.Count;
            var a1 = recentTurns[n - 4];
            var b1 = recentTurns[n - 3];
            var a2 = recentTurns[n - 2];
            var b2 = recentTurns[n - 1];
            if (a1.BotId == a2.BotId &&
                b1.BotId == b2.BotId &&
                a1.BotId != b1.BotId &&
                a1.ToolCount == 0 && b1.ToolCount == 0 && a2.ToolCount == 0 && b2.ToolCount == 0 &&
                (string.Equals(a1.NormalizedContent, a2.NormalizedContent, StringComparison.Ordinal) ||
                 string.Equals(b1.NormalizedContent, b2.NormalizedContent, StringComparison.Ordinal)))
            {
                return true;
            }
        }

        return false;
    }

    // AfterLastEdit: only a run that completed after the turn's last file edit counts (evidence must be fresh).
    private sealed record ToolClaimRule(
        string Claim, System.Text.RegularExpressions.Regex Pattern, string[] VerifyingTools, bool AfterLastEdit = false);

    private static readonly string[] FileEditTools = ["room_write_file", "room_edit_file"];

    private static System.Text.RegularExpressions.Regex ClaimRegex(string pattern) =>
        new(pattern, System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    // Phrases where a bot states a tool result as fact. English plus the Italian phrasings users chat in.
    private static readonly ToolClaimRule[] ToolClaimRules =
    [
        new("an issue, ticket or work item",
            ClaimRegex(
                @"issue\s+(numero\s+)?#?\d+\s+(creata|aperta)|creata\s+(la\s+)?issue(\s+numero\s+\d+)?|ho\s+creato\s+(la\s+|una\s+)?(issue|ticket)" +
                @"|\b(created|opened|filed)\s+(?:(?:a|an|the|new|jira|github|azure|devops)\s+){0,3}(issue|ticket|work\s+item|bug)\b" +
                @"|\b(created|opened|filed)\b[^.\n]{0,40}(?-i:\b[A-Z][A-Z0-9]+-\d+\b)" +
                // By number or by count: "created #12", "Issue created: #12", "both issues filed". Not "opened #12", which
                // is as often a pull request, and not "no issues filed".
                @"|\b(?:created|filed)\s+(?:new\s+)?(?:issues?\s+)?\**#\d+|\bissues?\s+(?:created|filed)\s*:?\s*\**#\d+" +
                @"|\b(?:both|two|three|[1-9]\d*)\s+(?:new\s+)?issues\s+(?:(?:were|are|have\s+been)\s+)?(?:now\s+)?(?:filed|created)\b"),
            ["github_create_issue", "github_list_issues", "jira_create_issue", "jira_get_issue", "jira_search_issues",
             "devops_create_work_item", "devops_get_work_item", "devops_query_work_items",
             "terminal_exec_critical", "cli_run_agent"]),
        new("a sent notification",
            ClaimRegex(
                @"\b(sent|posted|delivered)\s+(?:(?:a|an|the)\s+)?(notification|webhook|alert)\b|\bho\s+inviato\s+(la\s+|una\s+)?notifica"),
            ["notify_webhook"]),
        new("a command run or its output",
            ClaimRegex(
                @"\bI\s+(?:have\s+)?(?:ran|run|executed)\s+(?:`|the\s+(?:command|script)\b)|\b(?:command|script)\s+(?:output|returned|printed)\b" +
                @"|\bexit\s+code\s+\d+|\bho\s+eseguito\s+(il\s+)?comando"),
            ["terminal_exec", "terminal_exec_critical", "cli_run_agent"]),
        // ponytail: keyword heuristic, conditional wording ("once tests pass") excluded by a lookbehind; the prompt policy covers the rest.
        new("passing tests or build, a push or a merge",
            ClaimRegex(
                @"(?<!\b(?:once|when|until|unless|if|after|before|so\s+that|make\s+sure|quando|finch[eé]|se)\s+(?:the\s+|all\s+|(?:tutti\s+)?i\s+)?)" +
                @"\b(?:tests?\s+(?:are\s+|now\s+)?(?:pass(?:es|ed|ing)?|green)\b|test\s+passano\b)" +
                @"|\bbuild\s+(?:succeeded|passe[sd]|is\s+green|ok\b|riuscit[ao])" +
                @"|\b(?:merged|pushed)\s+(?:the\s+|my\s+|this\s+)?(?:PR|pull\s+request|branch|changes|commits?)\b" +
                @"|\b(?:PR|pull\s+request)\s+#?\d*\s*(?:was|has\s+been)\s+merged\b"),
            ["terminal_exec", "terminal_exec_critical", "cli_run_agent"],
            AfterLastEdit: true),
    ];

    /// <summary>Closing sentence of every <see cref="UnverifiedToolClaimNotice"/>; the speaker selector keys on it.</summary>
    public const string UnverifiedClaimMarker = "The result is not verified.";

    /// <summary>
    /// Returns a visible warning when a bot states a tool result (an issue created, a notification sent, a
    /// command run) but no tool of that kind completed in the same turn (guards against fabricated results).
    /// </summary>
    public static string? UnverifiedToolClaimNotice(string content, IReadOnlyList<TurnToolCall> toolCalls)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return null;
        }

        var lastEdit = -1;
        for (var i = 0; i < toolCalls.Count; i++)
        {
            if (toolCalls[i].Status == "done" && FileEditTools.Contains(toolCalls[i].Name))
            {
                lastEdit = i;
            }
        }

        var unverified = ToolClaimRules
            .Where(rule => rule.Pattern.IsMatch(content) &&
                           !toolCalls.Where((_, i) => !rule.AfterLastEdit || i > lastEdit)
                               .Any(c => c.Status == "done" && rule.VerifyingTools.Contains(c.Name)))
            .Select(rule => $"{rule.Claim} (expected a completed {string.Join(", ", rule.VerifyingTools)} call{(rule.AfterLastEdit ? " after the last file edit" : string.Empty)})")
            .ToList();

        return unverified.Count == 0
            ? null
            : $"⚠️ System note: this message refers to {string.Join("; and to ", unverified)}, but no such tool call completed successfully in this turn. {UnverifiedClaimMarker}";
    }
}
