using System.Reflection;
using Asterly.Api.Plugins;

namespace Asterly.Api.Tests;

/// <summary>
/// Issue 505: AGENTS.md documents which commands the read-only terminal channel accepts, and the team types those
/// commands from the doc. Nothing checked the document against TerminalCommandClassifier's real allowlists, so a
/// classifier edit could silently make our own instructions wrong - the drift class #496 fixed for docs/default-skills.md.
/// Reads the private allowlists by reflection on purpose: production code stays untouched, so the doc cannot be
/// changed to a fake accessor to make this green.
/// </summary>
public sealed class AgentsMdCommandDocTests
{
    private const string ChannelMarker = "Read-only terminal channel.";

    /// <summary>
    /// The repo root is the ancestor that holds both AGENTS.md and Asterly.sln, so a stray AGENTS.md in a parent
    /// folder cannot make this pin a foreign file.
    /// </summary>
    private static string RepoFile(params string[] parts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !(File.Exists(Path.Combine(dir.FullName, "AGENTS.md")) && File.Exists(Path.Combine(dir.FullName, "Asterly.sln"))))
        {
            dir = dir.Parent;
        }

        return Path.Combine([dir?.FullName ?? throw new FileNotFoundException("AGENTS.md (next to Asterly.sln) was not found above the test binaries."), .. parts]);
    }

    /// <summary>The accepted-commands sentence of the read-only-channel bullet, up to "It rejects".</summary>
    private static string DocumentedAcceptsClause()
    {
        var bullet = DocumentedChannelBullet();
        var rejects = bullet.IndexOf("It rejects", StringComparison.Ordinal);
        Assert.True(rejects > 0, $"The read-only-channel bullet in {RepoFile("AGENTS.md")} no longer separates accepts from rejects.");
        return bullet[..rejects];
    }

    /// <summary>The whole "Read-only terminal channel." bullet, continuation lines joined.</summary>
    private static string DocumentedChannelBullet()
    {
        var path = RepoFile("AGENTS.md");
        var lines = File.ReadAllLines(path);
        var start = Array.FindIndex(lines, l => l.Contains(ChannelMarker, StringComparison.Ordinal));
        Assert.True(start >= 0, $"AGENTS.md ({path}) no longer has a \"{ChannelMarker}\" bullet to parse.");

        var marker = lines[start].IndexOf(ChannelMarker, StringComparison.Ordinal);
        var text = lines[start].Substring(marker + ChannelMarker.Length);
        for (var i = start + 1; i < lines.Length && !lines[i].StartsWith("- ", StringComparison.Ordinal) && !lines[i].StartsWith("## ", StringComparison.Ordinal); i++)
        {
            text = text + " " + lines[i].Trim();
        }

        return text;
    }

    /// <summary>Every backticked token of the accepts clause, e.g. "git status", "branch -a|-r", "gh &lt;resource&gt; list|view".</summary>
    private static List<string> DocumentedTokens(string clause) =>
        clause.Split('`')
            .Where((t, i) => i % 2 == 1)
            .Select(t => t.Trim())
            .Where(t => t.Length > 0)
            .ToList();

    private static HashSet<string> DocumentedGitSubcommands(string clause)
    {
        var subcommands = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var token in DocumentedTokens(clause))
        {
            var name = token.StartsWith("git ", StringComparison.OrdinalIgnoreCase) ? token[4..] : token;
            // Skip the global-option and gh tokens; a subcommand is the first word, options start with '-'.
            if (name.StartsWith('-') || name.StartsWith("gh ", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var word = name.Split([' ', '|'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            if (word is not null && !word.StartsWith('<') && word.All(c => char.IsLetter(c) || c == '-'))
            {
                subcommands.Add(word);
            }
        }

        // "status" comes from "git status"; the remaining bare words (log, diff, show, ...) are listed without a prefix.
        return subcommands;
    }

    /// <summary>The option tokens documented for "branch", e.g. -a, -r, --list, --show-current.</summary>
    private static HashSet<string> DocumentedBranchOptions(string clause)
    {
        var options = new HashSet<string>(StringComparer.Ordinal);
        foreach (var token in DocumentedTokens(clause))
        {
            if (!token.StartsWith("branch ", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (var part in token[7..].Split('|', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                if (part.StartsWith('-'))
                {
                    options.Add(part);
                }
            }
        }

        return options;
    }

    /// <summary>
    /// The forms promised in the "It rejects" half of the bullet. A form is either prefixed with its program
    /// (`git grep`, `gh api`) or a bare git form (`worktree add|remove|prune`, `branch -d|-D|-m`), whose alternatives
    /// are the last word. Shell constructs the sentence names (`>`, `&`, `pwsh`) and `<placeholder>` tokens are
    /// skipped: they are gated by the workspace/forbidden checks rather than by the allowlists.
    /// A bare word is checked both as a git form and as a program, so no vocabulary is needed to tell them apart.
    /// </summary>
    public static IEnumerable<object[]> DocumentedRejectedForms()
    {
        var bullet = DocumentedChannelBullet();
        var rejects = bullet.IndexOf("It rejects", StringComparison.Ordinal);
        Assert.True(rejects >= 0, $"The read-only-channel bullet in {RepoFile("AGENTS.md")} no longer has an \"It rejects\" clause to parse.");

        var tokens = bullet[rejects..].Split('`')
            .Where((t, i) => i % 2 == 1)
            .Select(t => t.Trim())
            .Where(t => t.Length > 0 && !t.Contains('<') && !t.Contains('>') && !t.Contains('&'))
            .ToList();

        var forms = new List<string>();
        foreach (var token in tokens)
        {
            if (token.StartsWith("git ", StringComparison.OrdinalIgnoreCase) || token.StartsWith("gh ", StringComparison.OrdinalIgnoreCase))
            {
                forms.Add(token);
                continue;
            }

            if (!token.All(c => char.IsLetter(c) || c == '-' || c == ' ' || c == '|'))
            {
                continue;
            }

            var space = token.LastIndexOf(' ');
            var prefix = space < 0 ? token : token[..(space + 1)];
            var last = space < 0 ? "" : token[(space + 1)..];
            var alternatives = last.Length == 0 ? [""] : last.Split('|', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            forms.AddRange(alternatives.Select(a => $"git {prefix}{a}".Trim()));
            forms.AddRange(alternatives.Select(a => $"{prefix}{a}".Trim()));
        }

        forms = forms.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        Assert.True(forms.Count >= 8, $"Only {forms.Count} rejected forms were parsed out of the \"It rejects\" clause: {string.Join(", ", forms)}");
        return forms.Select(f => new object[] { f });
    }

    [Theory]
    [MemberData(nameof(DocumentedRejectedForms))]
    public void EveryDocumentedRejectedFormIsGated(string command) =>
        Assert.False(TerminalCommandClassifier.IsReadOnly(command),
            $"AGENTS.md promises the read-only channel rejects this, but the classifier accepts it: {command}");

    // Criterion 2 of #505: the claims of the same sentence that are not word lists, so an allowlist edit that
    // contradicts them is reported by name. "-p" = --paginate is pinned by #504's own test (503-paginate-option).
    [Theory]
    [InlineData("git -P status", true)]
    [InlineData("git --paginate status", false)]
    [InlineData("git -C . status", true)]
    public void DocumentedChannelBehaviourMatchesTheSentence(string command, bool expected) =>
        Assert.Equal(expected, TerminalCommandClassifier.IsReadOnly(command));

    private static HashSet<string> Allowlist(string fieldName)
    {
        var field = typeof(TerminalCommandClassifier).GetField(fieldName, BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(field);
        return (HashSet<string>)field!.GetValue(null)!;
    }

    [Fact]
    public void EveryDocumentedReadOnlyCommandIsInTheClassifierAllowlists()
    {
        var clause = DocumentedAcceptsClause();

        var documented = DocumentedGitSubcommands(clause);
        Assert.True(documented.Count > 0, $"No git subcommand was parsed out of: {clause}");
        var undocumented = documented.Except(Allowlist("ReadOnlyGitSubcommands"), StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        Assert.True(undocumented.Length == 0,
            $"AGENTS.md tells the team to run git subcommands the read-only channel does not allow: {string.Join(", ", undocumented)}");

        // "gh <resource> list|view|status|checks": the actions after the placeholder resource.
        var notAllowed = GhActions(clause).Except(Allowlist("ReadOnlyGhActions"), StringComparer.OrdinalIgnoreCase).ToArray();
        Assert.True(notAllowed.Length == 0,
            $"AGENTS.md documents gh actions the channel does not allow: {string.Join(", ", notAllowed)}");
    }

    [Fact]
    public void EveryClassifierAllowlistEntryIsDocumented()
    {
        var clause = DocumentedAcceptsClause();
        var documented = DocumentedGitSubcommands(clause);
        var allowed = Allowlist("ReadOnlyGitSubcommands");

        var missing = allowed.Except(documented, StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        Assert.True(missing.Length == 0,
            "The read-only channel allows git subcommands AGENTS.md never names, so the team's instructions are now wrong: "
            + string.Join(", ", missing));

        var documentedBranchOptions = DocumentedBranchOptions(clause);
        var listingOptions = Allowlist("ListingBranchOptions");
        var undocumentedOptions = listingOptions.Except(documentedBranchOptions, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        Assert.True(undocumentedOptions.Length == 0,
            "git branch listing options are allowed but undocumented: " + string.Join(", ", undocumentedOptions));
    }

    /// <summary>The action words of the documented "gh &lt;resource&gt; list|view|..." token.</summary>
    private static string[] GhActions(string clause) =>
        DocumentedTokens(clause)
            .Where(t => t.StartsWith("gh ", StringComparison.OrdinalIgnoreCase))
            .SelectMany(t => t.Split(' ', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            .Skip(1)
            .SkipWhile(p => p.StartsWith('<', StringComparison.Ordinal))
            .SelectMany(p => p.Split('|', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            .Where(p => p.All(char.IsLetter))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    // The doc writes the gh resources as a placeholder ("gh <resource> list|view|status|checks"), so no assertion can
    // read that half of the surface from prose. This is the list the placeholder stands for: which GitHub reads need
    // no approval. Adding a resource is a security-relevant decision, so it has to change here, in the allowlist and
    // in the AGENTS.md sentence in the same PR (507).
    private static readonly string[] GhResourcesTheDocPlaceholderCovers = ["run", "issue", "pr", "release", "repo", "workflow", "auth"];

    [Fact]
    public void GhResourceSurfaceIsExactlyWhatThePlaceholderCovers()
    {
        var allowed = Allowlist("ReadOnlyGhResources");
        var unexpected = allowed.Except(GhResourcesTheDocPlaceholderCovers, StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        Assert.True(unexpected.Length == 0,
            "The read-only channel approves gh resources AGENTS.md's \"gh <resource>\" placeholder was never reviewed for: "
            + string.Join(", ", unexpected) + ". Document them in that sentence and in GhResourcesTheDocPlaceholderCovers in the same PR.");

        var uncovered = GhResourcesTheDocPlaceholderCovers.Except(allowed, StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        Assert.True(uncovered.Length == 0,
            "AGENTS.md tells the team these gh reads need no approval but the classifier gates them: " + string.Join(", ", uncovered));
    }

    [Fact]
    public void GhActionSurfaceIsExactlyWhatTheDocLists()
    {
        var documented = GhActions(DocumentedAcceptsClause());
        Assert.True(documented.Length >= 3, $"Only {documented.Length} gh actions were parsed out of the accepts clause: {string.Join(", ", documented)}");
        var unexpected = Allowlist("ReadOnlyGhActions").Except(documented, StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        Assert.True(unexpected.Length == 0,
            "gh actions are allowed without approval but AGENTS.md does not document them: " + string.Join(", ", unexpected));
    }

    /// <summary>
    /// Issue 993: two sections are cited by file name and heading from the asterly-conventions skill
    /// (DefaultSkillCatalog.cs), which is composed into every non-general bot prompt. Nothing checked that the cited
    /// headings still exist, so a rename here left each prompt pointing at a rule a bot cannot read.
    /// </summary>
    [Theory]
    [InlineData("## Merging by bots")]
    [InlineData("- **Web lane in the bots' terminal channel.**")]
    public void HeadingsCitedByTheConventionsSkillStillExist(string anchor)
    {
        var path = RepoFile("AGENTS.md");
        Assert.Contains(anchor, File.ReadAllText(path));
    }

    /// <summary>One case per documented "branch" option, so a doc claim the classifier does not honour is red (507).</summary>
    public static IEnumerable<object[]> DocumentedBranchOptionForms()
    {
        var options = DocumentedBranchOptions(DocumentedAcceptsClause());
        Assert.True(options.Count >= 5, $"Only {options.Count} branch options were parsed out of the accepts clause: {string.Join(", ", options)}");
        return options.OrderBy(o => o, StringComparer.Ordinal).Select(o => new object[] { "git branch " + o });
    }

    [Theory]
    [MemberData(nameof(DocumentedBranchOptionForms))]
    public void EveryDocumentedBranchOptionIsReadOnly(string command) =>
        Assert.True(TerminalCommandClassifier.IsReadOnly(command),
            $"AGENTS.md tells the team to run this through the read-only channel, but the classifier gates it: {command}");

    // Criterion 3: one case per documented branch listing option, so a documented command that stops working is
    // reported by name rather than as a set comparison.
    [Theory]
    [InlineData("git branch -a")]
    [InlineData("git branch -r")]
    [InlineData("git branch -l")]
    [InlineData("git branch -v")]
    [InlineData("git branch --all")]
    [InlineData("git branch --remotes")]
    [InlineData("git branch --list")]
    [InlineData("git branch --verbose")]
    [InlineData("git branch --show-current")]
    [InlineData("git worktree list")]
    [InlineData("git config --get user.name")]
    [InlineData("git ls-files")]
    [InlineData("git rev-parse --short HEAD")]
    [InlineData("git shortlog -s -n")]
    [InlineData("git describe --tags")]
    public void DocumentedReadOnlyCommandsPassTheClassifier(string command) =>
        Assert.True(TerminalCommandClassifier.IsReadOnly(command),
            $"AGENTS.md tells the team to run this through the read-only channel, but the classifier gates it: {command}");

    [Theory]
    [InlineData("git worktree add ../x main")]
    [InlineData("git worktree prune")]
    [InlineData("git branch -d feature")]
    [InlineData("git branch feature")]
    public void DocumentedWriteFormsStayGated(string command) =>
        Assert.False(TerminalCommandClassifier.IsReadOnly(command),
            $"AGENTS.md lists this as a write form needing approval, but the classifier accepts it: {command}");

    // Issue 984: the same four web commands were listed in the Project "Checks:" bullet AND in the "Web lane in the
    // bots' terminal channel." pitfall bullet, kept in sync by nothing. The pitfall bullet is now the single source
    // and the Checks bullet only points at it, so the pin here is that the pointer resolves and that no command is
    // duplicated - not that two copies of prose still agree (Critic's finding on #984: doc-vs-doc equality is green
    // by construction and freezes wording).
    private const string WebLaneMarker = "Web lane in the bots' terminal channel.";

    /// <summary>The Project "Checks:" bullet, continuation lines joined.</summary>
    private static string DocumentedChecksBullet()
    {
        var path = RepoFile("AGENTS.md");
        var lines = File.ReadAllLines(path);
        var start = Array.FindIndex(lines, l => l.StartsWith("- Checks:", StringComparison.Ordinal));
        Assert.True(start >= 0, $"AGENTS.md ({path}) no longer has a \"- Checks:\" bullet to parse.");

        var text = lines[start]["- Checks:".Length..];
        for (var i = start + 1; i < lines.Length && !lines[i].StartsWith("- ", StringComparison.Ordinal) && !lines[i].StartsWith("## ", StringComparison.Ordinal); i++)
        {
            text = text + " " + lines[i].Trim();
        }

        return text;
    }

    [Fact]
    public void ChecksBulletPointsAtTheWebLaneBullet()
    {
        var bullet = DocumentedChecksBullet();
        Assert.Contains("dotnet test Asterly.sln", bullet, StringComparison.Ordinal);

        var path = RepoFile("AGENTS.md");
        var lines = File.ReadAllLines(path);
        Assert.True(Array.Exists(lines, l => l.Contains(WebLaneMarker, StringComparison.Ordinal)),
            $"AGENTS.md ({path}) no longer has a \"{WebLaneMarker}\" bullet, so the Checks bullet points at a section that does not exist.");
        Assert.Contains(WebLaneMarker.TrimEnd('.'), DocumentedChecksBullet(), StringComparison.Ordinal);
    }

    [Fact]
    public void ChecksBulletDoesNotDuplicateTheWebLaneCommands()
    {
        var bullet = DocumentedChecksBullet();
        var duplicated = DocumentedTokens(bullet).Where(t => t.Contains("verifyDepsBeforeRun", StringComparison.Ordinal)).ToArray();
        Assert.True(duplicated.Length == 0,
            "The web-lane commands are listed in both the Checks bullet and the Web-lane bullet; the Checks bullet must only point, "
            + "otherwise the two copies can drift again (#984). Duplicated: " + string.Join(" | ", duplicated));
    }

    [Fact]
    public void WebLaneBulletStillListsEveryHoistedSafeCheck()
    {
        // Expected set written out here on purpose, not parsed out of AGENTS.md: an edit that drops a command from the
        // doc must go red rather than move the expectation along with it.
        var path = RepoFile("AGENTS.md");
        var text = string.Join(" ", File.ReadAllLines(path));
        var start = text.IndexOf(WebLaneMarker, StringComparison.Ordinal);
        Assert.True(start >= 0, $"AGENTS.md ({path}) lost its \"{WebLaneMarker}\" bullet.");
        var end = text.IndexOf("- **LLM endpoint down.**", start, StringComparison.Ordinal);
        Assert.True(end > start, "The Web-lane bullet no longer ends before the next pitfall bullet, so its commands cannot be parsed.");
        var bullet = text[start..end];

        foreach (var expected in new[] { "exec tsc -b", "run lint", "run audit:tokens", "exec vitest run" })
        {
            Assert.Contains(expected, bullet, StringComparison.Ordinal);
            var withoutFlag = bullet.Split(expected).Length - 1;
            var withFlag = bullet.Split("verifyDepsBeforeRun=false " + expected).Length - 1;
            Assert.Equal(withoutFlag, withFlag);
        }
    }
}
