using Asterly.Api.Data;
using Asterly.Api.Plugins;
using Microsoft.Extensions.AI;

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
        var args = CliAgentPluginProvider.BuildProcessArguments("agy", ["-p", "fix the bug"], skipPermissions: false);

        Assert.Equal(new[] { "-p", "fix the bug" }, args);
    }

    [Fact]
    public void AgyPrintMode_AddsSkipFlagOnlyWhenExplicitlyConfigured()
    {
        var args = CliAgentPluginProvider.BuildProcessArguments("agy", ["-p", "fix the bug"], skipPermissions: true);
        Assert.Equal(new[] { "--dangerously-skip-permissions", "-p", "fix the bug" }, args);

        // The flag must not be duplicated when the caller already passed it, and not added to other CLIs.
        var already = CliAgentPluginProvider.BuildProcessArguments(
            "agy", ["--dangerously-skip-permissions", "-p", "hi"], skipPermissions: true);
        Assert.Equal(new[] { "--dangerously-skip-permissions", "-p", "hi" }, already);

        var codex = CliAgentPluginProvider.BuildProcessArguments("codex", ["-p", "hi"], skipPermissions: true);
        Assert.Equal(new[] { "-p", "hi" }, codex);
    }
}
