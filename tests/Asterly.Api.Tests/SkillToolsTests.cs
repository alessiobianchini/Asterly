using Asterly.Api.Orchestration;
using Asterly.Api.Skills;
using Microsoft.Extensions.AI;

namespace Asterly.Api.Tests;

public sealed class SkillToolsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "asterly-skilltools-" + Guid.NewGuid().ToString("N"));

    public SkillToolsTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private AgentSkillScan ScanWith(params (string Name, string Description, string Body)[] skills)
    {
        foreach (var (name, description, body) in skills)
        {
            var dir = Path.Combine(_root, name);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "SKILL.md"), $"---\nname: {name}\ndescription: {description}\n---\n{body}\n");
        }

        return AgentSkillLoader.Scan(_root, []);
    }

    private static async Task<string> Call(AITool tool, string name, string? file = null)
    {
        var function = Assert.IsAssignableFrom<AIFunction>(tool);
        var result = await function.InvokeAsync(new AIFunctionArguments { ["name"] = name, ["file"] = file });
        return result?.ToString() ?? string.Empty;
    }

    [Fact]
    public void Create_ReturnsNothingWhenThereIsNoActiveSkill()
    {
        Assert.Null(SkillTools.Create(ScanWith()));
    }

    [Fact]
    public async Task SkillLoad_ReturnsTheBodyOfAnActiveSkillAndAReadableErrorOtherwise()
    {
        var tool = SkillTools.Create(ScanWith(("pdf-tools", "Work with PDFs.", "STEP ONE")))!;

        Assert.Equal("skill_load", tool.Name);
        Assert.Contains("STEP ONE", await Call(tool, "pdf-tools"));
        Assert.Contains("no active skill", await Call(tool, "missing"), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("not part of this skill", await Call(tool, "pdf-tools", "../escape.txt"), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Context_ListsNameAndDescriptionOfActiveSkillsButNeverTheBody()
    {
        var scan = ScanWith(("pdf-tools", "Work with PDFs.", "SECRET-BODY"));

        var context = SkillTools.DescribeForPrompt(scan)!;

        Assert.Contains("pdf-tools: Work with PDFs.", context);
        Assert.Contains("skill_load", context);
        Assert.DoesNotContain("SECRET-BODY", context);
        Assert.Null(SkillTools.DescribeForPrompt(new AgentSkillScan([], [])));
    }

    [Fact]
    public void SkillLoad_IsClassifiedAsReadOnly()
    {
        Assert.Equal(ApprovalTier.Tier0, ApprovalClassificationRegistry.ExplicitToolTiers["skill_load"]);
    }
}
