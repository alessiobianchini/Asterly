using MAFBot.Api.Data;
using MAFBot.Api.Plugins;
using Microsoft.Extensions.AI;

namespace MAFBot.Api.Tests;

public class LocalTerminalPluginProviderTests
{
    [Fact]
    public void IsAllowedShell_AllowsConfiguredShellsAndRejectsArbitraryBinaries()
    {
        Assert.True(LocalTerminalPluginProvider.IsAllowedShell("powershell"));
        Assert.True(LocalTerminalPluginProvider.IsAllowedShell("pwsh"));
        Assert.True(LocalTerminalPluginProvider.IsAllowedShell("cmd"));
        Assert.True(LocalTerminalPluginProvider.IsAllowedShell("bash"));
        Assert.True(LocalTerminalPluginProvider.IsAllowedShell("sh"));

        Assert.False(LocalTerminalPluginProvider.IsAllowedShell("python"));
        Assert.False(LocalTerminalPluginProvider.IsAllowedShell("notepad.exe"));
        Assert.False(LocalTerminalPluginProvider.IsAllowedShell(string.Empty));
    }

    [Fact]
    public async Task TestConnectionAsync_ValidatesShellAndAllowedWorkspaces()
    {
        var provider = new LocalTerminalPluginProvider();
        var missingWs = new PluginRegistryEntry
        {
            Id = Guid.NewGuid(),
            Name = "term",
            Kind = LocalTerminalPluginProvider.PluginKind,
            EndpointOrCommand = OperatingSystem.IsWindows() ? "cmd" : "sh",
            ConfigJson = "{}"
        };

        var missingResult = await provider.TestConnectionAsync(missingWs, CancellationToken.None);
        Assert.False(missingResult.Ok);
        Assert.Contains("allowedWorkspaces", missingResult.Message, StringComparison.OrdinalIgnoreCase);

        var tempDir = Directory.CreateTempSubdirectory("mafbot-term-test-");
        try
        {
            var validEntry = new PluginRegistryEntry
            {
                Id = Guid.NewGuid(),
                Name = "term",
                Kind = LocalTerminalPluginProvider.PluginKind,
                EndpointOrCommand = OperatingSystem.IsWindows() ? "cmd" : "sh",
                ConfigJson = System.Text.Json.JsonSerializer.Serialize(new { allowedWorkspaces = tempDir.FullName })
            };

            var okResult = await provider.TestConnectionAsync(validEntry, CancellationToken.None);
            Assert.True(okResult.Ok);
            Assert.Contains("ready", okResult.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task CreateTools_RespectsApprovalPolicyAndSandboxBoundary()
    {
        var tempDir = Directory.CreateTempSubdirectory("mafbot-term-exec-");
        var outsideDir = Directory.CreateTempSubdirectory("mafbot-term-outside-");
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

            var gatedBot = new BotDefinition
            {
                Id = Guid.NewGuid(),
                Name = "Dev",
                ApprovalPolicy = ApprovalPolicy.CriticalOnly
            };
            var gatedTools = provider.CreateTools(entry, gatedBot);
            Assert.Single(gatedTools);
            Assert.IsType<ApprovalRequiredAIFunction>(gatedTools[0]);

            var openBot = new BotDefinition
            {
                Id = Guid.NewGuid(),
                Name = "Dev",
                ApprovalPolicy = ApprovalPolicy.None
            };
            var openTools = provider.CreateTools(entry, openBot);
            var fn = Assert.IsAssignableFrom<AIFunction>(openTools[0]);

            var blockedResult = await fn.InvokeAsync(new AIFunctionArguments(new Dictionary<string, object?>
            {
                ["command"] = "echo should-not-run",
                ["workingDirectory"] = outsideDir.FullName
            }));
            Assert.Contains("outside configured allowedWorkspaces", blockedResult?.ToString() ?? string.Empty);

            var allowedResult = await fn.InvokeAsync(new AIFunctionArguments(new Dictionary<string, object?>
            {
                ["command"] = "echo hello-mafbot",
                ["workingDirectory"] = tempDir.FullName
            }));
            var text = allowedResult?.ToString() ?? string.Empty;
            Assert.Contains("[exitCode: 0]", text);
            Assert.Contains("hello-mafbot", text);
        }
        finally
        {
            tempDir.Delete(recursive: true);
            outsideDir.Delete(recursive: true);
        }
    }
}
