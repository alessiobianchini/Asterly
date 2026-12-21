using Asterly.Api.Data;
using Asterly.Api.Plugins;
using Microsoft.Extensions.AI;

namespace Asterly.Api.Tests;

/// <summary>
/// Issue 455: the "red PRs cannot merge" limit of decision 0006 must be code, not only an instruction. A gh
/// invocation that asks GitHub to merge despite failing checks (--admin) is refused in both channels that reach
/// gh with free arguments: terminal_exec_critical / Turbo terminal and cli_run_agent.
/// </summary>
public class GhMergeBypassTests
{
    [Theory]
    [InlineData("pr", "merge", "455", "--admin")]
    [InlineData("pr", "merge", "--admin=true")]
    [InlineData("pr", "merge", "-R", "owner/repo", "--admin")]
    [InlineData("--repo", "owner/repo", "pr", "merge", "455", "--admin")]
    [InlineData("pr", "merge", "455", "--squash", "--admin")]
    public void MergeBypass_IsRefused(params string[] args)
    {
        Assert.True(CliAgentPluginProvider.IsMergeBypass("gh", args),
            $"455: 'gh {string.Join(' ', args)}' merges over red checks and must be refused.");
    }

    // The REST merge endpoint needs no --admin flag: an admin token simply merges over red checks, so the endpoint
    // itself is the bypass lane (455 review). A bot never needs it, reads go through pr view / pr checks.
    [Theory]
    [InlineData("api", "-X", "PUT", "repos/owner/repo/pulls/455/merge")]
    [InlineData("api", "repos/owner/repo/pulls/455/merge", "-f", "sha=abc123")]
    [InlineData("api", "-X", "PUT", "https://api.github.com/repos/owner/repo/pulls/455/merge")]
    [InlineData("api", "-X", "POST", "repos/owner/repo/merges")]
    [InlineData("--repo", "owner/repo", "api", "pulls/455/merge")]
    public void MergeEndpointViaApi_IsRefused(params string[] args)
    {
        Assert.True(CliAgentPluginProvider.IsMergeBypass("gh", args),
            $"455: 'gh {string.Join(' ', args)}' merges through the REST endpoint and must be refused.");
    }

    [Theory]
    // The form AGENTS.md prescribes for a bot merge stays allowed.
    [InlineData("pr", "merge", "455", "--squash", "--delete-branch", "--match-head-commit", "abc123")]
    [InlineData("pr", "merge", "455", "--auto")]
    [InlineData("pr", "view", "455")]
    [InlineData("issue", "list", "--state", "open")]
    [InlineData("api", "repos/owner/repo/pulls")]
    [InlineData("api", "repos/owner/repo/pulls/455", "--jq", ".merge_commit_sha")]
    [InlineData("api", "repos/owner/repo/commits/abc/status")]
    public void NormalGhCalls_StayAllowed(params string[] args)
    {
        Assert.False(CliAgentPluginProvider.IsMergeBypass("gh", args),
            $"455: 'gh {string.Join(' ', args)}' must stay allowed.");
    }

    [Theory]
    [InlineData("gh pr merge 455 --admin")]
    [InlineData("gh pr merge 455 --admin=false")]
    [InlineData("git status; gh pr merge 455 --admin")]
    [InlineData("gh --repo owner/repo pr merge 455 --admin")]
    [InlineData("gh pr merge 455 --ad''min")]
    [InlineData("gh.exe pr merge 455 --admin")]
    [InlineData("gh api -X PUT repos/owner/repo/pulls/455/merge")]
    // 860 AC2: the CLI plugin strips the flag, but the terminal plugin allowlists shells that can start the same
    // binaries, where that strip never runs. The bypass has to be caught on that path too.
    [InlineData("agy -p fix the bug --dangerously-skip-permissions")]
    [InlineData("agy -p hi --dangerously-skip-permissions=true")]
    [InlineData("agy --dangerously-skip'-'permissions")]
    [InlineData("claude --dangerously-skip-permissions")]
    [InlineData("codex exec --dangerously-skip-permissions")]
    [InlineData("C:\\tools\\agy.exe -p hi --dangerously-skip-permissions")]
    [InlineData("git status && agy -p hi --DANGEROUSLY-SKIP-PERMISSIONS")]
    public void TerminalMergeBypass_IsRefused(string command)
    {
        Assert.True(TerminalCommandClassifier.HasPrivilegeBypass(command),
            $"'{command}' bypasses a supervisor-only limit and must be refused in the terminal channel.");
    }

    [Theory]
    [InlineData("gh pr merge 455 --squash --delete-branch --match-head-commit abc123")]
    [InlineData("gh pr view 455")]
    [InlineData("git push -u origin fix/455-admin-bypass")]
    [InlineData("Select-String -Path src\\a.cs -Pattern admin")]
    // 860: widening HasPrivilegeBypass to the agent CLIs must not turn ordinary runs of those same binaries into
    // bypass attempts - only naming the flag may.
    [InlineData("agy -p fix the bug")]
    [InlineData("agy --help")]
    [InlineData("claude -p hi --model sonnet")]
    [InlineData("codex exec --sandbox read-only build it")]
    [InlineData("gh pr checks 860")]
    [InlineData("git log --oneline -3")]
    public void TerminalNormalCommands_StayAllowed(string command)
    {
        Assert.False(TerminalCommandClassifier.HasPrivilegeBypass(command),
            $"'{command}' must stay allowed.");
    }

    // The predicate now answers for two different bypasses, so the refusal a human reads must name the one that
    // fired: an always-"--admin" message would misdescribe an agent-CLI attempt (#860).
    [Theory]
    [InlineData("agy -p hi --dangerously-skip-permissions", "dangerously-skip-permissions")]
    [InlineData("claude --dangerously-skip-permissions=true", "dangerously-skip-permissions")]
    [InlineData("gh pr merge 455 --admin", "--admin")]
    [InlineData("gh api -X PUT repos/owner/repo/pulls/455/merge", "merge")]
    public void PrivilegeBypass_NamesTheKindThatFired(string command, string expectedInReason)
    {
        var reason = TerminalCommandClassifier.FindPrivilegeBypass(command);

        Assert.NotNull(reason);
        Assert.Contains(expectedInReason, reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PrivilegeBypass_NoBypass_HasNoReason()
    {
        Assert.Null(TerminalCommandClassifier.FindPrivilegeBypass("git status"));
        Assert.Null(TerminalCommandClassifier.FindPrivilegeBypass(""));
    }

    [Fact]
    public async Task CliRunAgent_RefusesMergeBypassThroughTheToolItself()
    {
        // The refusal has to live in the tool, not only in the helper: a refactor that moves the check away from
        // cli_run_agent must turn this red.
        var tempDir = Directory.CreateTempSubdirectory("mafbot-cli-455-");
        try
        {
            var provider = new CliAgentPluginProvider();
            var entry = new PluginRegistryEntry
            {
                Id = Guid.NewGuid(),
                Name = "CliAgent",
                Kind = CliAgentPluginProvider.PluginKind,
                EndpointOrCommand = "gh",
                IsEnabled = true,
                ConfigJson = System.Text.Json.JsonSerializer.Serialize(new
                {
                    allowedWorkspaces = tempDir.FullName,
                    timeoutSeconds = "30"
                })
            };
            var bot = new BotDefinition { Id = Guid.NewGuid(), Name = "Dev", ApprovalPolicy = ApprovalPolicy.None };
            var fn = Assert.IsAssignableFrom<AIFunction>(Assert.Single(provider.CreateTools(entry, bot.ApprovalPolicy)));

            var result = await fn.InvokeAsync(new AIFunctionArguments(new Dictionary<string, object?>
            {
                ["promptOrArgs"] = "pr merge 455 --admin",
                ["workingDirectory"] = tempDir.FullName
            }));

            var text = result?.ToString() ?? string.Empty;
            Assert.True(text.Contains("Refused", StringComparison.Ordinal),
                "455: cli_run_agent must refuse a red-check merge bypass before starting the process.");
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task TerminalCritical_RefusesMergeBypassThroughTheToolItself()
    {
        // terminal_exec_critical (and the Turbo variant) get a single human approval for anything state-changing;
        // the bypass must be refused before the process starts, so gh is never reached.
        var tempDir = Directory.CreateTempSubdirectory("mafbot-term-455-");
        try
        {
            var provider = new LocalTerminalPluginProvider();
            var entry = new PluginRegistryEntry
            {
                Id = Guid.NewGuid(),
                Name = "term",
                Kind = LocalTerminalPluginProvider.PluginKind,
                EndpointOrCommand = OperatingSystem.IsWindows() ? "cmd" : "sh",
                ConfigJson = System.Text.Json.JsonSerializer.Serialize(new
                {
                    allowedWorkspaces = tempDir.FullName,
                    timeoutSeconds = "30"
                })
            };
            var bot = new BotDefinition { Id = Guid.NewGuid(), Name = "Dev", ApprovalPolicy = ApprovalPolicy.None };
            var fn = Assert.IsAssignableFrom<AIFunction>(Assert.Single(provider.CreateTools(entry, bot.ApprovalPolicy)));

            // 673: a typed result preserves model guidance while letting the audit record a refusal.
            var refused = Assert.IsType<ToolRefusalResult>(ToolRefusalResult.FromFunctionResult(await fn.InvokeAsync(new AIFunctionArguments(new Dictionary<string, object?>
            {
                ["command"] = "gh pr merge 455 --admin",
                ["workingDirectory"] = tempDir.FullName
            }))));

            Assert.Contains("--admin", refused.Message, StringComparison.Ordinal);
            Assert.Contains("supervisor", refused.Message, StringComparison.Ordinal);
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task TerminalTurboMode_RefusesMergeBypass()
    {
        var tempDir = Directory.CreateTempSubdirectory("mafbot-turbo-455-");
        try
        {
            var provider = new LocalTerminalPluginProvider();
            var entry = new PluginRegistryEntry
            {
                Id = Guid.NewGuid(),
                Name = "term",
                Kind = LocalTerminalPluginProvider.PluginKind,
                EndpointOrCommand = OperatingSystem.IsWindows() ? "cmd" : "sh",
                ConfigJson = System.Text.Json.JsonSerializer.Serialize(new { allowedWorkspaces = tempDir.FullName })
            };
            var bot = new BotDefinition { Id = Guid.NewGuid(), Name = "Dev", ApprovalPolicy = ApprovalPolicy.None };
            var fn = Assert.IsAssignableFrom<AIFunction>(Assert.Single(provider.CreateTurboModeTools(entry, bot.ApprovalPolicy)));

            // 673: Turbo Mode uses the same typed refusal result.
            var refused = Assert.IsType<ToolRefusalResult>(ToolRefusalResult.FromFunctionResult(await fn.InvokeAsync(new AIFunctionArguments(new Dictionary<string, object?>
            {
                ["command"] = "gh pr merge 455 --admin",
                ["workingDirectory"] = tempDir.FullName
            }))));

            Assert.Contains("--admin", refused.Message, StringComparison.Ordinal);
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    // 860 AC2 at the seam that enforces it: the terminal plugin runs shells, so agy/claude/codex are reachable here
    // even though cli_run_agent's own strip never sees that path. The refusal must come before the process starts.
    [Fact]
    public async Task TerminalCritical_RefusesAgentCliApprovalBypass()
    {
        var tempDir = Directory.CreateTempSubdirectory("mafbot-term-860-");
        try
        {
            var provider = new LocalTerminalPluginProvider();
            var entry = new PluginRegistryEntry
            {
                Id = Guid.NewGuid(),
                Name = "term",
                Kind = LocalTerminalPluginProvider.PluginKind,
                EndpointOrCommand = OperatingSystem.IsWindows() ? "cmd" : "sh",
                ConfigJson = System.Text.Json.JsonSerializer.Serialize(new { allowedWorkspaces = tempDir.FullName })
            };
            var bot = new BotDefinition { Id = Guid.NewGuid(), Name = "Dev", ApprovalPolicy = ApprovalPolicy.None };
            var fn = Assert.IsAssignableFrom<AIFunction>(Assert.Single(provider.CreateTools(entry, bot.ApprovalPolicy)));

            var refused = Assert.IsType<ToolRefusalResult>(ToolRefusalResult.FromFunctionResult(await fn.InvokeAsync(new AIFunctionArguments(new Dictionary<string, object?>
            {
                ["command"] = "agy -p hi --dangerously-skip-permissions",
                ["workingDirectory"] = tempDir.FullName
            }))));

            Assert.Contains("dangerously-skip-permissions", refused.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("--admin", refused.Message, StringComparison.Ordinal);
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }
}
