using System.ComponentModel;
using System.Text;
using Microsoft.Extensions.AI;

namespace Asterly.Api.Skills;

/// <summary>
/// The read-only side of Agent Skills: a one-line catalog in the prompt and a <c>skill_load</c> tool that returns a
/// skill's body or reference file on demand, so only descriptions cost tokens until a skill is needed. A skill is
/// advice; loading one does not grant any permission or tool.
/// </summary>
public static class SkillTools
{
    public const string ToolName = "skill_load";

    /// <summary>The <c>skill_load</c> tool, or null when no skill is active.</summary>
    public static AITool? Create(AgentSkillScan scan)
    {
        var active = scan.Skills.Where(s => s.Active).ToDictionary(s => s.Name, StringComparer.Ordinal);
        if (active.Count == 0)
        {
            return null;
        }

        return AIFunctionFactory.Create(
            ([Description("Name of the skill, as listed in the skills catalog.")] string name,
             [Description("Optional file inside the skill folder (for example references/guide.md); omit to read SKILL.md.")] string? file = null) =>
                Load(active, name, file),
            name: ToolName,
            description: "Read the instructions of a listed skill (SKILL.md) or one of its reference files. Skills are guidance only and grant no permissions.");
    }

    /// <summary>The prompt section listing active skills by name and description only; null when there are none.</summary>
    public static string? DescribeForPrompt(AgentSkillScan scan)
    {
        var active = scan.Skills.Where(s => s.Active).ToList();
        if (active.Count == 0)
        {
            return null;
        }

        var text = new StringBuilder();
        text.AppendLine("Available skills (advisory guidance; read one with the skill_load tool when it fits the task):");
        foreach (var skill in active)
        {
            text.AppendLine($"- {skill.Name}: {skill.Description}");
        }

        return text.ToString().TrimEnd();
    }

    private static string Load(IReadOnlyDictionary<string, AgentSkill> active, string name, string? file)
    {
        if (!active.TryGetValue(name?.Trim() ?? string.Empty, out var skill))
        {
            return $"There is no active skill named '{name}'. Use one of: {string.Join(", ", active.Keys.Order(StringComparer.Ordinal))}.";
        }

        try
        {
            var read = AgentSkillLoader.ReadFile(skill, file);
            return read.Truncated
                ? $"{read.Text}\n\n[Truncated at {AgentSkillLoader.MaxReadChars} characters.]"
                : read.Text;
        }
        catch (InvalidOperationException ex)
        {
            return ex.Message;
        }
    }
}
