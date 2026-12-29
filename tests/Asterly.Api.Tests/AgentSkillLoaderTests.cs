using Asterly.Api.Skills;

namespace Asterly.Api.Tests;

public sealed class AgentSkillLoaderTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "asterly-skills-" + Guid.NewGuid().ToString("N"));

    public AgentSkillLoaderTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        // Remove links first so the recursive delete never walks into the targets.
        var workspace = Path.Combine(_root, "ws");
        foreach (var dir in Directory.Exists(workspace) ? Directory.GetDirectories(workspace) : [])
        {
            if (new DirectoryInfo(dir).LinkTarget is not null)
            {
                Directory.Delete(dir);
            }
        }

        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private string Skill(string baseDir, string folder, string? content)
    {
        var dir = Path.Combine(_root, baseDir, folder);
        Directory.CreateDirectory(dir);
        if (content is not null)
        {
            File.WriteAllText(Path.Combine(dir, "SKILL.md"), content);
        }

        return dir;
    }

    private static string Doc(string name, string description, string body = "Body text.") =>
        $"---\nname: {name}\ndescription: {description}\n---\n{body}\n";

    [Fact]
    public void Scan_LoadsAValidSkillWithNameAndDescriptionOnly()
    {
        Skill("global", "pdf-tools", Doc("pdf-tools", "Work with PDF files.", "SECRET-BODY"));

        var result = AgentSkillLoader.Scan(Path.Combine(_root, "global"), []);

        var skill = Assert.Single(result.Skills);
        Assert.Equal("pdf-tools", skill.Name);
        Assert.Equal("Work with PDF files.", skill.Description);
        Assert.Equal(AgentSkillSource.Global, skill.Source);
        Assert.True(skill.Active);
        Assert.Empty(result.Invalid);
        Assert.DoesNotContain("SECRET-BODY", skill.Description);
    }

    [Theory]
    [InlineData("no frontmatter at all", "frontmatter")]
    [InlineData("---\nname: bad-skill\n---\nbody", "description")]
    [InlineData("---\ndescription: x\n---\nbody", "name")]
    [InlineData("---\nname: other-name\ndescription: x\n---\nbody", "folder")]
    [InlineData("---\nname: Bad_Skill\ndescription: x\n---\nbody", "name")]
    public void Scan_ListsAnInvalidSkillWithItsReasonInsteadOfLoadingIt(string content, string reasonPart)
    {
        Skill("global", "bad-skill", content);

        var result = AgentSkillLoader.Scan(Path.Combine(_root, "global"), []);

        Assert.Empty(result.Skills);
        var issue = Assert.Single(result.Invalid);
        Assert.Contains(reasonPart, issue.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Scan_RejectsAnOversizedSkillFile()
    {
        Skill("global", "huge", Doc("huge", "x", new string('a', AgentSkillLoader.MaxSkillFileBytes + 1)));

        var result = AgentSkillLoader.Scan(Path.Combine(_root, "global"), []);

        Assert.Empty(result.Skills);
        Assert.Contains("large", Assert.Single(result.Invalid).Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Scan_RoomSkillOverridesAGlobalOneAndBothAreListed()
    {
        Skill("global", "review", Doc("review", "Global review."));
        var workspace = Path.Combine(_root, "ws");
        Skill("ws/.claude/skills", "review", Doc("review", "Room review."));

        var result = AgentSkillLoader.Scan(Path.Combine(_root, "global"), [workspace]);

        Assert.Equal(2, result.Skills.Count);
        Assert.Equal("Room review.", Assert.Single(result.Skills, s => s.Active).Description);
        Assert.Equal(AgentSkillSource.Room, Assert.Single(result.Skills, s => s.Active).Source);
        Assert.Equal("Global review.", Assert.Single(result.Skills, s => !s.Active).Description);
    }

    [Fact]
    public void Scan_FindsRoomSkillsInTheThreeWorkspaceLocations()
    {
        var workspace = Path.Combine(_root, "ws");
        Skill("ws/.claude/skills", "a-skill", Doc("a-skill", "A."));
        Skill("ws/.agents/skills", "b-skill", Doc("b-skill", "B."));
        Skill("ws/skills", "c-skill", Doc("c-skill", "C."));

        var result = AgentSkillLoader.Scan(null, [workspace]);

        Assert.Equal(["a-skill", "b-skill", "c-skill"], result.Skills.Select(s => s.Name).Order().ToArray());
    }

    [Fact]
    public void Scan_ListsASkillOnceWhenTheSameRoomFolderIsAllowedTwice()
    {
        var workspace = Path.Combine(_root, "ws");
        Skill("ws/.claude/skills", "one-skill", Doc("one-skill", "One."));

        // The same folder written twice, and once with a trailing separator: one folder, so one scan.
        var result = AgentSkillLoader.Scan(null, [workspace, workspace, workspace + Path.DirectorySeparatorChar]);

        var skill = Assert.Single(result.Skills);
        Assert.True(skill.Active);
        Assert.Empty(result.Invalid);
    }

    [Fact]
    public void ReadFile_ReturnsTheBodyAndReferencesButNeverAPathOutsideTheSkillFolder()
    {
        var dir = Skill("global", "docs-skill", Doc("docs-skill", "Docs.", "Read references/guide.md"));
        Directory.CreateDirectory(Path.Combine(dir, "references"));
        File.WriteAllText(Path.Combine(dir, "references", "guide.md"), "GUIDE");
        File.WriteAllText(Path.Combine(_root, "global", "outside.txt"), "OUTSIDE");
        var skill = Assert.Single(AgentSkillLoader.Scan(Path.Combine(_root, "global"), []).Skills);

        Assert.Contains("Read references/guide.md", AgentSkillLoader.ReadFile(skill, null).Text);
        Assert.Equal("GUIDE", AgentSkillLoader.ReadFile(skill, "references/guide.md").Text);
        Assert.Throws<InvalidOperationException>(() => AgentSkillLoader.ReadFile(skill, "../outside.txt"));
        Assert.Throws<InvalidOperationException>(() => AgentSkillLoader.ReadFile(skill, Path.Combine(_root, "global", "outside.txt")));
        Assert.Throws<InvalidOperationException>(() => AgentSkillLoader.ReadFile(skill, "references/missing.md"));
    }

    [Fact]
    public void ReadFile_CapsTheTextAndSaysSo()
    {
        var dir = Skill("global", "long-skill", Doc("long-skill", "Long."));
        File.WriteAllText(Path.Combine(dir, "big.md"), new string('z', AgentSkillLoader.MaxReadChars + 500));
        var skill = Assert.Single(AgentSkillLoader.Scan(Path.Combine(_root, "global"), []).Skills);

        var read = AgentSkillLoader.ReadFile(skill, "big.md");

        Assert.True(read.Truncated);
        Assert.Equal(AgentSkillLoader.MaxReadChars, read.Text.Length);
    }

    [Theory]
    [InlineData("skills", "")]
    [InlineData(".claude", "skills")]
    public void Scan_DoesNotFollowALinkedContainerOutOfTheAllowedFolders(string link, string below)
    {
        var workspace = Path.Combine(_root, "ws");
        var outside = Path.Combine(_root, "outside");
        Directory.CreateDirectory(workspace);
        WriteSkillFile(Path.Combine(outside, below, "leaky"), "leaky");
        if (!RoomFilesystemLinkTests.TryCreateDirectoryLink(Path.Combine(workspace, link), outside))
        {
            return;
        }

        var result = AgentSkillLoader.Scan(null, [workspace]);

        Assert.Empty(result.Skills);
        Assert.Equal("The folder is a link that leads outside the room's allowed folders.", Assert.Single(result.Invalid).Reason);
    }

    // This is the positive case: it needs the OS to traverse the link, which a sandbox with RedirectionGuard or
    // without symlink privileges refuses. Creating the link is not enough to prove it, so the capability probe in
    // JunctionCapableFactAttribute decides whether the case runs, and says why when it does not (#1028).
    [JunctionCapableFact]
    public void Scan_FollowsALinkedContainerThatStaysInsideTheAllowedFolders()
    {
        var workspace = Path.Combine(_root, "ws");
        var shared = Path.Combine(_root, "shared");
        Directory.CreateDirectory(workspace);
        WriteSkillFile(Path.Combine(shared, "handy"), "handy");
        Assert.True(RoomFilesystemLinkTests.TryCreateDirectoryLink(Path.Combine(workspace, "skills"), shared),
            "On a machine that can follow links, failing to create one here is the product's problem, not the sandbox's.");

        Assert.Equal("handy", Assert.Single(AgentSkillLoader.Scan(null, [workspace, shared]).Skills).Name);
    }

    private static void WriteSkillFile(string folder, string name)
    {
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "SKILL.md"), $"---\nname: {name}\ndescription: Test skill.\n---\nBody\n");
    }
}
