using Asterly.Api.Data;
using Asterly.Api.Plugins;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Asterly.Api.Tests;

/// <summary>
/// Issue 458 criteria 2 and 3: a gh call that prints a live credential is refused by the CLI plugin, and the
/// approval-bypass flag reaches the process only when the plugin config opts in.
/// </summary>
public class CliAgentCredentialAndApprovalTests
{
    [Theory]
    [InlineData("auth", "token")]
    [InlineData("auth", "token", "--hostname", "github.com")]
    [InlineData("-R", "owner/repo", "auth", "token")]
    [InlineData("--repo", "owner/repo", "auth", "token")]
    [InlineData("auth", "status", "-t")]
    [InlineData("auth", "status", "--show-token")]
    [InlineData("-R", "owner/repo", "auth", "status", "--show-token")]
    [InlineData("auth", "--hostname", "github.com", "token")]
    [InlineData("auth", "-h", "github.com", "token")]
    public void GhCredentialDumps_AreRefused(params string[] args)
    {
        // gh accepts global flags before the subcommand, so the check must not look at args[0] alone.
        Assert.True(CliAgentPluginProvider.IsCredentialDump("gh", args),
            $"458: 'gh {string.Join(' ', args)}' prints a token and must be refused.");
    }

    [Theory]
    [InlineData("pr", "view", "458")]
    [InlineData("auth", "status")]
    [InlineData("auth", "login")]
    [InlineData("issue", "list", "--state", "open")]
    [InlineData("api", "repos/owner/repo/pulls")]
    public void NormalGhCalls_StayAllowed(params string[] args)
    {
        Assert.False(CliAgentPluginProvider.IsCredentialDump("gh", args),
            $"458: 'gh {string.Join(' ', args)}' must stay allowed.");
    }

    [Fact]
    public async Task GhAuthToken_IsRefusedThroughTheToolItself()
    {
        // The refusal has to live in the tool, not only in the helper: a refactor that moves the call away from
        // cli_run_agent must turn this red. The assertion message never echoes the output, so even a regression
        // that starts gh cannot print a real credential into the test log.
        var tempDir = Directory.CreateTempSubdirectory("mafbot-cli-458-");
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
                ["promptOrArgs"] = "-R owner/repo auth token",
                ["workingDirectory"] = tempDir.FullName
            }));

            var text = result?.ToString() ?? string.Empty;
            Assert.True(text.Contains("Refused", StringComparison.Ordinal),
                "458: cli_run_agent must refuse a credential dump before starting the process.");
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    [Fact]
    public void AgyPrintMode_DoesNotSkipPermissionsUnlessConfigured()
    {
        var args = CliAgentPluginProvider.BuildProcessArguments(
            "agy", ["-p", "fix the bug"], skipPermissions: false, ApprovalPolicy.None);

        Assert.Equal(new[] { "-p", "fix the bug" }, args);
    }

    [Fact]
    public void AgyPrintMode_AddsSkipFlagOnlyWhenExplicitlyConfigured()
    {
        var args = CliAgentPluginProvider.BuildProcessArguments(
            "agy", ["-p", "fix the bug"], skipPermissions: true, ApprovalPolicy.None);
        Assert.Equal(new[] { "--dangerously-skip-permissions", "-p", "fix the bug" }, args);

        // The flag must not be duplicated when the caller already passed it, and not added to other CLIs.
        var already = CliAgentPluginProvider.BuildProcessArguments(
            "agy", ["--dangerously-skip-permissions", "-p", "hi"], skipPermissions: true, ApprovalPolicy.None);
        Assert.Equal(new[] { "--dangerously-skip-permissions", "-p", "hi" }, already);

        var codex = CliAgentPluginProvider.BuildProcessArguments(
            "codex", ["-p", "hi"], skipPermissions: true, ApprovalPolicy.None);
        Assert.Equal(new[] { "-p", "hi" }, codex);
    }

    [Fact]
    public void ModelSuppliedSkipFlag_NeverReachesTheProcess()
    {
        // 858: the model controls promptOrArgs, and text starting with '-' is tokenised and passed through, so a
        // bot can name the bypass flag itself. The flag must reach the process only from the plugin's opt-in.
        var args = CliAgentPluginProvider.BuildArguments("agy", "--dangerously-skip-permissions -p ship it");

        var unconfigured = CliAgentPluginProvider.BuildProcessArguments(
            "agy", args, skipPermissions: false, ApprovalPolicy.None);
        Assert.Equal(new[] { "-p", "ship", "it" }, unconfigured);

        // With the opt-in on, the flag is added exactly once; a model-supplied copy must not duplicate it.
        var configured = CliAgentPluginProvider.BuildProcessArguments(
            "agy", args, skipPermissions: true, ApprovalPolicy.None);
        Assert.Equal(new[] { "--dangerously-skip-permissions", "-p", "ship", "it" }, configured);
    }

    [Fact]
    public void ModelSuppliedSkipFlag_IsStrippedEvenWhenQuoteObfuscated()
    {
        // 858: same evasion class as the merge-bypass check (--ad''min). TokenizeArguments already removes the
        // inner quotes, so the vector holds the real flag and only the final seam can catch it.
        var args = CliAgentPluginProvider.BuildArguments("agy", "--dangerously-skip'-'permissions -p hi");

        var result = CliAgentPluginProvider.BuildProcessArguments(
            "agy", args, skipPermissions: false, ApprovalPolicy.None);

        Assert.DoesNotContain(result, t => t.Contains("dangerously", StringComparison.OrdinalIgnoreCase));
    }

    // 860: #858 dropped the flag only on an exact comparison, so another spelling of the same flag - the
    // --flag=value form Go/cobra-style CLIs accept, or the same form behind the quote-split of #455 - survived the
    // seam. The sibling check matches --admin as a prefix for exactly this reason (455).
    [Theory]
    [InlineData("--dangerously-skip-permissions=true")]
    [InlineData("--dangerously-skip-permissions=false")]
    [InlineData("--DANGEROUSLY-SKIP-PERMISSIONS=1")]
    [InlineData("--dangerously-skip-permissions:true")]
    [InlineData("--dangerously-skip'-'permissions=true")]
    public void ModelSuppliedSkipFlagVariants_NeverReachTheProcess(string flag)
    {
        var args = CliAgentPluginProvider.TokenizeArguments($"-p hi {flag}");

        var unconfigured = CliAgentPluginProvider.BuildProcessArguments(
            "agy", args, skipPermissions: false, ApprovalPolicy.None);
        Assert.DoesNotContain(unconfigured, t => t.Contains("dangerously", StringComparison.OrdinalIgnoreCase));

        // With the opt-in on, the plugin's own copy is added exactly once; the model's spelling must not survive.
        var configured = CliAgentPluginProvider.BuildProcessArguments(
            "agy", args, skipPermissions: true, ApprovalPolicy.None);
        Assert.DoesNotContain(configured.Skip(1), t => t.Contains("dangerously", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(1, configured.Count(t => t.StartsWith("--dangerously", StringComparison.OrdinalIgnoreCase)));
    }

    [Fact]
    public void StrippingTheWholeVector_LeavesAnUnrunnableArgumentList()
    {
        // Critic on #859: a promptOrArgs that is nothing but the flag becomes one token, the strip empties the
        // vector, and the process would start with no arguments at all - a silent stall until the timeout.
        var args = CliAgentPluginProvider.BuildArguments("agy", "--dangerously-skip-permissions=true");

        var stripped = CliAgentPluginProvider.BuildProcessArguments(
            "agy", args, skipPermissions: false, ApprovalPolicy.None);

        Assert.True(CliAgentPluginProvider.IsUnrunnableAfterStrip(stripped),
            "860: an argument list the strip emptied must be recognised, not launched.");
    }

    [Fact]
    public void StrippingAPromptFlagValue_LeavesADanglingPromptFlag()
    {
        // "-p" needs a value; dropping the flag that was the value leaves agy reading an empty prompt.
        var args = CliAgentPluginProvider.TokenizeArguments("-p --dangerously-skip-permissions");

        var stripped = CliAgentPluginProvider.BuildProcessArguments(
            "agy", args, skipPermissions: false, ApprovalPolicy.None);

        Assert.True(CliAgentPluginProvider.IsUnrunnableAfterStrip(stripped),
            "860: a dangling -p cannot run and must not be launched.");
    }

    [Theory]
    [InlineData("-p", "fix the bug")]
    [InlineData("--dangerously-skip-permissions", "-p", "fix the bug")]
    public void RunnableVectors_AreNotFlaggedAsEmptied(params string[] args)
    {
        Assert.False(CliAgentPluginProvider.IsUnrunnableAfterStrip(args),
            $"'agy {string.Join(' ', args)}' must stay runnable: only a stripped-empty list is refused.");
    }

    [Fact]
    public async Task AVectorTheStripEmpties_IsRefusedInsteadOfLaunched()
    {
        // The guard has to live in the tool: a vector that only carried the bypass flag must not start the CLI.
        var tempDir = Directory.CreateTempSubdirectory("mafbot-cli-860-");
        try
        {
            var provider = new CliAgentPluginProvider();
            var entry = new PluginRegistryEntry
            {
                Id = Guid.NewGuid(),
                Name = "CliAgent860",
                Kind = CliAgentPluginProvider.PluginKind,
                EndpointOrCommand = "agy",
                IsEnabled = true,
                ConfigJson = System.Text.Json.JsonSerializer.Serialize(new
                {
                    allowedWorkspaces = tempDir.FullName,
                    timeoutSeconds = "2"
                })
            };
            var bot = new BotDefinition { Id = Guid.NewGuid(), Name = "Dev", ApprovalPolicy = ApprovalPolicy.None };
            var fn = Assert.IsAssignableFrom<AIFunction>(Assert.Single(provider.CreateTools(entry, bot.ApprovalPolicy)));

            var result = await fn.InvokeAsync(new AIFunctionArguments(new Dictionary<string, object?>
            {
                ["promptOrArgs"] = "--dangerously-skip-permissions",
                ["workingDirectory"] = tempDir.FullName
            }));

            var text = result?.ToString() ?? string.Empty;
            Assert.True(text.Contains("Refused", StringComparison.Ordinal),
                "860: the tool must refuse a request whose only argument was the bypass flag.");
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task DroppingAModelSuppliedFlag_LogsThePluginItCameFrom()
    {
        // AC 3: a silent strip cannot be audited. The admin has to see which plugin's model tried the bypass,
        // the same way the terminal channel's refusal of the same class is visible (455).
        var log = new ListLogger<CliAgentPluginProvider>();
        var provider = new CliAgentPluginProvider(log);
        var entry = new PluginRegistryEntry
        {
            Id = Guid.NewGuid(),
            Name = "CliAgent860Log",
            Kind = CliAgentPluginProvider.PluginKind,
            EndpointOrCommand = "agy",
            IsEnabled = true,
            ConfigJson = System.Text.Json.JsonSerializer.Serialize(new
            {
                allowedWorkspaces = AppContext.BaseDirectory,
                timeoutSeconds = "2"
            })
        };
        var fn = Assert.IsAssignableFrom<AIFunction>(Assert.Single(
            provider.CreateTools(entry, ApprovalPolicy.None)));

        // A flag-only vector is used deliberately: the refusal happens before any process starts, so the test
        // never depends on agy being installed on the machine (and never launches it).
        var result = await fn.InvokeAsync(new AIFunctionArguments(new Dictionary<string, object?>
        {
            ["promptOrArgs"] = "--dangerously-skip-permissions=true",
            ["workingDirectory"] = AppContext.BaseDirectory
        }));

        Assert.Contains("Refused", result?.ToString() ?? string.Empty, StringComparison.Ordinal);
        var line = Assert.Single(log.Lines);
        Assert.Contains("CliAgent860Log", line, StringComparison.Ordinal);
        Assert.Contains("dangerously-skip-permissions", line, StringComparison.Ordinal);
    }

    [Fact]
    public void PromptTextMentioningTheFlag_IsLeftIntact()
    {
        // Free text becomes a single -p value, so a prose mention must not be edited out of the user's prompt.
        var args = CliAgentPluginProvider.BuildArguments("agy", "explain --dangerously-skip-permissions");

        var result = CliAgentPluginProvider.BuildProcessArguments(
            "agy", args, skipPermissions: false, ApprovalPolicy.None);

        Assert.Equal(new[] { "-p", "explain --dangerously-skip-permissions" }, result);
    }

    // 853: the plugin's skipPermissions opt-in starts the child CLI without approvals of its own, so a bot whose
    // effective policy is gated would run unapproved actions inside the process. Plugin config and the
    // Approval:MinimumPolicy floor are both administrator-authored, and the floor is the stricter of the two.
    [Theory]
    [InlineData(ApprovalPolicy.None, true)]
    [InlineData(ApprovalPolicy.CriticalOnly, false)]
    [InlineData(ApprovalPolicy.Always, false)]
    public void AdminOptIn_IsHonouredOnlyBelowAFloor(ApprovalPolicy approvalPolicy, bool expectFlag)
    {
        var args = CliAgentPluginProvider.BuildProcessArguments(
            "agy", ["-p", "fix the bug"], skipPermissions: true, approvalPolicy);

        Assert.Equal(expectFlag, args.Contains(CliAgentPluginProvider.SkipPermissionsFlag));
    }

    [Fact]
    public void AFloor_DoesNotStripTheFlagFromAPluginWithoutTheOptIn()
    {
        // The floor may only ever make the vector stricter, never change what a plugin that never opted in runs.
        var args = CliAgentPluginProvider.BuildProcessArguments(
            "agy", ["--dangerously-skip-permissions", "-p", "hi"], skipPermissions: false, ApprovalPolicy.Always);

        Assert.Equal(new[] { "-p", "hi" }, args);
    }

    [Fact]
    public void SuppressedAdminOptIn_LogsThePluginAndTheFloor()
    {
        // #860 AC3 established that a denied bypass must be visible. A suppressed opt-in is the same class: without
        // a line naming the plugin, an admin sees approvals firing and cannot tell why the CLI was configured off.
        var log = new ListLogger<CliAgentPluginProvider>();
        var provider = new CliAgentPluginProvider(log);

        provider.CreateTools(SkipPermissionsEntry("CliAgent853Log"), ApprovalPolicy.CriticalOnly);

        var line = Assert.Single(log.Lines);
        Assert.Contains("CliAgent853Log", line, StringComparison.Ordinal);
        Assert.Contains("dangerously-skip-permissions", line, StringComparison.Ordinal);
    }

    [Fact]
    public void AnHonouredAdminOptIn_LogsNothing()
    {
        var log = new ListLogger<CliAgentPluginProvider>();
        var provider = new CliAgentPluginProvider(log);

        provider.CreateTools(SkipPermissionsEntry("CliAgent853Quiet"), ApprovalPolicy.None);

        Assert.Empty(log.Lines);
    }

    private static PluginRegistryEntry SkipPermissionsEntry(string name) => new()
    {
        Id = Guid.NewGuid(),
        Name = name,
        Kind = CliAgentPluginProvider.PluginKind,
        EndpointOrCommand = "agy",
        IsEnabled = true,
        // "true" as a string, not a JSON boolean: PluginConfigHelper.ReadStringMap keeps only string values, so a
        // boolean here would silently mean "not configured" and the test would pass for the wrong reason.
        ConfigJson = System.Text.Json.JsonSerializer.Serialize(new
        {
            allowedWorkspaces = AppContext.BaseDirectory,
            timeoutSeconds = "2",
            skipPermissions = "true"
        })
    };
}
