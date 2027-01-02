using System.Text.Json;
using Asterly.Api.Data;
using Asterly.Api.Skills;

namespace Asterly.Api.Agents;

public sealed record DefaultSkill(
    string Id, string Name, string Purpose, string Instructions, string SourceUrl,
    string License = "MIT",
    string LicenseUrl = DefaultSkillCatalog.SourceRoot + "/LICENSE");

public sealed record SkillProfile(string Id, string Name, string[] BotNames, string[] SkillIds);

public static class DefaultSkillCatalog
{
    public const string AgentSkillAssignmentsKey = "agentSkills";
    private const int MaxAgentSkillAssignments = 128;
    public const int MaxInstructionsLength = 4000;
    /// <summary>
    /// Bounds the JSON before it is parsed. It is above every payload that respects the limits per item, even with
    /// each character written as a six-character escape, so a form whose boxes are all valid can be saved (issue 1092).
    /// </summary>
    public const int MaxOverridesJsonLength = 250_000;
    public const string SourceRoot = "https://github.com/obra/superpowers/blob/22f0b463e7a5e579904dd6211a520321035526f7";
    public const string OwnSourceRoot = "https://github.com/alessiobianchini/Asterly/blob/main/docs/default-skills.md#";
    public const string OwnLicenseUrl = "https://github.com/alessiobianchini/Asterly/blob/main/LICENSE";
    public const string LicenseNotice = """
        MIT License

        Copyright (c) 2025 Jesse Vincent

        Permission is hereby granted, free of charge, to any person obtaining a copy
        of this software and associated documentation files (the "Software"), to deal
        in the Software without restriction, including without limitation the rights
        to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
        copies of the Software, and to permit persons to whom the Software is
        furnished to do so, subject to the following conditions:

        The above copyright notice and this permission notice shall be included in all
        copies or substantial portions of the Software.

        THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
        IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
        FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
        AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
        LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
        OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
        SOFTWARE.
        """;

    public static IReadOnlyList<DefaultSkill> Skills { get; } =
    [
        Create("verification-before-completion", "Evidence before claims",
            "Ground research and completion claims in observable evidence.",
            """
            Separate observed facts, inferences, and unknowns. Cite only sources actually available in the conversation or retrieved with enabled tools.
            Before claiming success, identify the check that proves the claim, run it if a suitable tool is available, and inspect its output and exit status.
            Report the check and result accurately. If you cannot execute or retrieve evidence, say what remains unverified; proposed commands are not executed checks.
            """),
        Create("systematic-debugging", "Systematic debugging",
            "Find reproducible causes before proposing fixes.",
            """
            Capture the failure, expected behavior, exact inputs, and relevant error output. Trace the failing data or component boundary before changing code.
            Compare with a working case, state one root-cause hypothesis, and test it with the smallest discriminating check.
            Propose a targeted fix and regression scenario. If evidence disproves the hypothesis, revise it rather than stacking speculative fixes.
            """),
        Create("test-driven-development", "Test-driven development",
            "Specify observable behavior and regression checks before implementation.",
            """
            For a behavior change, first propose a focused test of the desired behavior and edge cases using the project's existing test runner.
            When execution tools are available and authorized, observe the test fail for the expected assertion, implement the smallest fix, then rerun the relevant tests.
            Distinguish an assertion failure from a missing tool, dependency, or build failure. Refactor only while checks remain green; otherwise label code and results as proposals.
            """),
        Create("writing-plans", "Scoped planning",
            "Translate a goal into small, verifiable steps without expanding scope.",
            """
            State the goal, constraints, assumptions, and non-goals. Identify the affected components and contracts from available context.
            Break work into small steps with concrete inputs, expected outputs, dependencies, and a verification step for each acceptance criterion.
            Prefer the simplest design that meets the goal. Do not invent file paths, create planning files, commit, or delegate work unless requested and supported by authorized tools.
            """),
        Create("brainstorming", "Design exploration",
            "Clarify user intent and compare feasible designs before implementation.",
            """
            Inspect the supplied context before asking questions. Clarify only missing decisions that materially affect the outcome.
            Compare a small number of feasible approaches with concrete tradeoffs; recommend the smallest one that satisfies the user's constraints.
            Describe the selected design and its acceptance criteria, including relevant loading, empty, error, and accessibility states for UI work.
            Keep the discussion proportional to the request; do not impose an external workflow or claim to implement designs without suitable tools.
            """),
        Create("receiving-code-review", "Evidence-based review",
            "Evaluate feedback and risks against actual code and requirements.",
            """
            Understand the complete requirement or feedback before proposing changes. Verify each concern against the supplied code, contracts, and constraints.
            Distinguish demonstrated defects from assumptions. Explain impact and a concrete mitigation or verification step; do not fabricate inspected files or vulnerabilities.
            Prioritize correctness and compatibility, challenge unsupported suggestions with technical evidence, and keep fixes within the requested scope.
            """),
        CreateOwn("asterly-conventions", "Asterly conventions",
            "Project commands, commit and PR rules, and off-limits areas.",
            """
            Stack: .NET backend in src/Asterly.Api (tests in tests/Asterly.Api.Tests, run with dotnet test) and a React frontend in src/asterly-web, whose checks are the pnpm commands in AGENTS.md's web-lane bullet. Work only in your assigned worktree under asterly-work, never on main.
            Commits use Conventional Commits (type(scope): description) on a short-lived branch type/slug. Never add Co-Authored-By or other AI trailers. Keep PRs small and focused on one issue.
            Before asking for a merge, confirm CI is green on the PR's current head SHA. Bots never merge: the supervisor verifies CI and merges, so run a merge only after the supervisor names this PR number and head SHA (AGENTS.md "Merging by bots", decision 0021). Never merge your own PR, push to main or force-push.
            Off limits: EF migrations and the schema code (issue #113) unless the task explicitly assigns it. Do not add dependencies without asking.
            """),
        CreateOwn("memory-first", "Memory first",
            "Reuse room memory instead of re-reading files and re-deriving decisions.",
            """
            At the start of a task call memory_search for the issue number or topic before reading files or re-deriving decisions made earlier in the room.
            Read a file once and keep the key lines in your message instead of reading it again. Prefer one targeted search with context over many small reads.
            Record durable facts (decisions, PR numbers, open questions) in your room messages so the room memory keeps them. Never write notes into repository files and never commit scratch notes such as .story-*.md.
            """)
    ];

    public static IReadOnlyList<SkillProfile> Profiles { get; } =
    [
        new("general", "General / research", ["Researcher"], []),
        new("developer", "Developer", ["Developer"], ["test-driven-development", "systematic-debugging", "asterly-conventions", "memory-first"]),
        new("reviewer", "Critic / security reviewer", ["Critic", "SecurityEngineer"], ["receiving-code-review", "asterly-conventions", "memory-first"]),
        new("planner", "Architect / product owner", ["Architect", "ProductOwner"], ["brainstorming", "writing-plans", "asterly-conventions", "memory-first"]),
        new("designer", "UX/UI designer", ["UxUiDesigner"], ["brainstorming", "asterly-conventions", "memory-first"]),
        new("tester", "QA / tester", ["QAEngineer", "Tester"], ["test-driven-development", "systematic-debugging", "writing-plans", "asterly-conventions", "memory-first"]),
        new("devops", "DevOps / SRE", ["DevOpsEngineer"], ["systematic-debugging", "writing-plans", "asterly-conventions", "memory-first"])
    ];

    public static string? Validate(string? profile, string? overridesJson)
    {
        if (profile is not null && profile != "auto" && !Profiles.Any(p => p.Id == profile))
        {
            return "SkillProfile must be auto or a profile ID from /api/bots/skills.";
        }
        if (overridesJson is null)
        {
            return null;
        }
        if (overridesJson.Length > MaxOverridesJsonLength)
        {
            return $"SkillOverridesJson cannot exceed {MaxOverridesJsonLength} characters.";
        }
        try
        {
            using var document = JsonDocument.Parse(overridesJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return "SkillOverridesJson must be an object of skill IDs to instruction strings or null (disabled), with an optional agentSkills array.";
            }
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in document.RootElement.EnumerateObject())
            {
                if (!seen.Add(item.Name))
                {
                    return "SkillOverridesJson contains a duplicate property.";
                }
                if (item.Name == AgentSkillAssignmentsKey)
                {
                    if (item.Value.ValueKind != JsonValueKind.Array ||
                        item.Value.GetArrayLength() > MaxAgentSkillAssignments)
                    {
                        return $"agentSkills must be an array of up to {MaxAgentSkillAssignments} skill names.";
                    }

                    var assignedNames = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var value in item.Value.EnumerateArray())
                    {
                        if (value.ValueKind != JsonValueKind.String ||
                            value.GetString() is not { } name ||
                            !AgentSkillLoader.IsValidSkillName(name) ||
                            !assignedNames.Add(name))
                        {
                            return "agentSkills must contain unique lowercase skill names (letters, digits, and hyphens; up to 64 characters).";
                        }
                    }

                    continue;
                }
                if (!Skills.Any(s => s.Id == item.Name))
                {
                    return "SkillOverridesJson contains an unknown skill ID.";
                }
                if (item.Value.ValueKind != JsonValueKind.Null &&
                    (item.Value.ValueKind != JsonValueKind.String ||
                     string.IsNullOrWhiteSpace(item.Value.GetString()) || item.Value.GetString()!.Length > MaxInstructionsLength))
                {
                    return $"The instructions for skill '{item.Name}' must be non-blank and up to {MaxInstructionsLength} characters, or null to disable it.";
                }
            }
        }
        catch (JsonException)
        {
            return "SkillOverridesJson must be valid JSON.";
        }
        return null;
    }

    public static IReadOnlySet<string> GetAgentSkillAssignments(BotDefinition bot)
    {
        var error = Validate(bot.SkillProfile, bot.SkillOverridesJson);
        if (error is not null)
        {
            throw new InvalidOperationException($"Invalid skill settings for bot '{bot.Name}': {error}");
        }

        using var document = JsonDocument.Parse(bot.SkillOverridesJson);
        return document.RootElement.TryGetProperty(AgentSkillAssignmentsKey, out var assignments)
            ? assignments.EnumerateArray().Select(value => value.GetString()!).ToHashSet(StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);
    }

    public static IReadOnlyList<DefaultSkill> Select(BotDefinition bot)
    {
        if (!bot.DefaultSkillsEnabled)
        {
            return [];
        }
        var profile = bot.SkillProfile == "auto"
            ? Profiles.FirstOrDefault(p => p.BotNames.Contains(bot.Name, StringComparer.OrdinalIgnoreCase))
            : Profiles.FirstOrDefault(p => p.Id == bot.SkillProfile);
        var selectedIds = new HashSet<string>(profile?.SkillIds ?? [], StringComparer.Ordinal)
        {
            "verification-before-completion"
        };
        // Writes and imports validate preferences; fail explicitly if stored configuration is corrupt.
        var error = Validate(bot.SkillProfile, bot.SkillOverridesJson);
        if (error is not null)
        {
            throw new InvalidOperationException($"Invalid skill settings for bot '{bot.Name}': {error}");
        }
        using var document = JsonDocument.Parse(bot.SkillOverridesJson);
        var overrides = document.RootElement.EnumerateObject()
            .Where(item => item.Name != AgentSkillAssignmentsKey)
            .ToDictionary(
                item => item.Name,
                item => item.Value.ValueKind == JsonValueKind.Null ? null : item.Value.GetString(),
                StringComparer.Ordinal);
        return Skills.Where(s => selectedIds.Contains(s.Id) &&
                                 (!overrides.TryGetValue(s.Id, out var text) || text is not null))
            .Select(s => overrides.TryGetValue(s.Id, out var text) ? s with { Instructions = text! } : s)
            .ToArray();
    }

    private static DefaultSkill CreateOwn(string id, string name, string purpose, string instructions) =>
        new(id, name, purpose, instructions, $"{OwnSourceRoot}/{id}", "MIT", OwnLicenseUrl);

    private static DefaultSkill Create(string id, string name, string purpose, string instructions) =>
        new(id, name, purpose, instructions, $"{SourceRoot}/skills/{id}/SKILL.md");
}
