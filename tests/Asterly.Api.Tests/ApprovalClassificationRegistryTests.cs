using Asterly.Api.Orchestration;
using Microsoft.Extensions.Configuration;

namespace Asterly.Api.Tests;

public class ApprovalClassificationRegistryTests
{
    [Theory]
    [InlineData("read_file", ApprovalTier.Tier0, true, "built-in")]
    [InlineData("write_file", ApprovalTier.Tier1, true, "built-in")]
    [InlineData("terminal_exec", ApprovalTier.Tier0, true, "built-in")]
    [InlineData("custom_lookup", ApprovalTier.Tier3, false, "fail-closed")]
    public void GetToolMetadata_ReportsEffectiveTierAndSource(
        string toolName,
        ApprovalTier expectedTier,
        bool expectedContextSensitivity,
        string expectedSource)
    {
        var metadata = ApprovalClassificationRegistry.GetToolMetadata(toolName);

        Assert.Equal(expectedTier, metadata.Tier);
        Assert.Equal(expectedContextSensitivity, metadata.IsContextSensitive);
        Assert.Equal(expectedSource, metadata.Source);
    }

    [Fact]
    public void GetToolMetadata_ReportsConfiguredOverride()
    {
        var overrides = new Dictionary<string, ApprovalTier>(StringComparer.OrdinalIgnoreCase)
        {
            ["custom_lookup"] = ApprovalTier.Tier1
        };

        var metadata = ApprovalClassificationRegistry.GetToolMetadata("custom_lookup", overrides);

        Assert.Equal(ApprovalTier.Tier1, metadata.Tier);
        Assert.Equal("override", metadata.Source);
    }

    [Theory]
    [InlineData("mcp_read_workspace")]
    [InlineData("custom_get_status")]
    [InlineData("file_read_everything")]
    [InlineData("terminal_exec_custom")]
    public void Classify_UnknownReadLikeToolsRequireApproval(string name)
    {
        var arguments = new Dictionary<string, object?> { ["command"] = "git status --short" };
        Assert.Equal(ApprovalTier.Tier3, ApprovalClassificationRegistry.Classify(name, arguments));
        Assert.True(ApprovalClassificationRegistry.RequiresApproval(name, null, ApprovalMode.Normal));
        Assert.True(ApprovalClassificationRegistry.RequiresApproval(name, arguments, ApprovalMode.Turbo));
    }

    [Fact]
    public void Classify_UnknownToolMayBeExplicitlyOverridden()
    {
        var overrides = new Dictionary<string, ApprovalTier>(StringComparer.OrdinalIgnoreCase)
        {
            ["mcp_read_workspace"] = ApprovalTier.Tier1
        };

        Assert.Equal(ApprovalTier.Tier1, ApprovalClassificationRegistry.Classify("mcp_read_workspace", overrides: overrides));
        Assert.Equal(ApprovalTier.Tier3, ApprovalClassificationRegistry.Classify(
            "mcp_read_workspace", new Dictionary<string, object?> { ["path"] = "../outside" }, overrides));
    }

    [Theory]
    [InlineData("read_file", null, ApprovalMode.Normal, false)]
    [InlineData("write_file", null, ApprovalMode.Normal, true)]
    [InlineData("file_delete", null, ApprovalMode.Normal, true)]
    [InlineData("shell", null, ApprovalMode.Normal, true)]
    [InlineData("read_file", null, ApprovalMode.Turbo, false)]
    [InlineData("write_file", null, ApprovalMode.Turbo, false)]
    [InlineData("file_delete", null, ApprovalMode.Turbo, true)]
    [InlineData("shell", null, ApprovalMode.Turbo, true)]
    public void RequiresApproval_UsesDocumentedModeMatrix(
        string toolName,
        string? command,
        ApprovalMode mode,
        bool expected)
    {
        IDictionary<string, object?>? arguments = command is null
            ? null
            : new Dictionary<string, object?> { ["command"] = command };

        Assert.Equal(expected, ApprovalClassificationRegistry.RequiresApproval(toolName, arguments, mode));
    }

    [Theory]
    [InlineData("github_list_issues", null, ApprovalTier.Tier0)]
    [InlineData("jira_search_issues", null, ApprovalTier.Tier0)]
    [InlineData("terminal_exec", "git status --short", ApprovalTier.Tier0)]
    [InlineData("terminal_exec", "dotnet test", ApprovalTier.Tier1)]
    [InlineData("terminal_exec_critical", "npm run build", ApprovalTier.Tier1)]
    [InlineData("terminal_exec_critical", "git add src; git commit -m update", ApprovalTier.Tier1)]
    [InlineData("terminal_exec_critical", "git push origin main", ApprovalTier.Tier2)]
    [InlineData("terminal_exec_critical", "git reset --hard", ApprovalTier.Tier2)]
    [InlineData("terminal_exec_critical", "git push --force origin main", ApprovalTier.Tier3)]
    [InlineData("terminal_exec_critical", "rm -rf ../secrets", ApprovalTier.Tier3)]
    [InlineData("terminal_exec_critical", "npm publish", ApprovalTier.Tier3)]
    [InlineData("file_create", null, ApprovalTier.Tier1)]
    [InlineData("file_delete", null, ApprovalTier.Tier2)]
    [InlineData("run_tests", null, ApprovalTier.Tier0)]
    [InlineData("run_tests", "--watch", ApprovalTier.Tier1)]
    [InlineData("notifier_send", null, ApprovalTier.Tier3)]
    [InlineData("github_create_issue", null, ApprovalTier.Tier3)]
    [InlineData("github_get_access_token", null, ApprovalTier.Tier3)]
    [InlineData("unknown_operation", null, ApprovalTier.Tier3)]
    public void Classify_MapsBuiltInAndContextSensitiveToolCalls(
        string toolName,
        string? command,
        ApprovalTier expected)
    {
        IDictionary<string, object?>? arguments = command is null
            ? null
            : new Dictionary<string, object?> { ["command"] = command };

        Assert.Equal(expected, ApprovalClassificationRegistry.Classify(toolName, arguments));
    }

    [Fact]
    public void Classify_UsesConfiguredOverrideForTool()
    {
        var options = ApprovalClassificationOptions.Read(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Approvals:ApprovalOverrides:write_file"] = "Tier0"
            })
            .Build());

        Assert.Equal(
            ApprovalTier.Tier0,
            ApprovalClassificationRegistry.Classify("write_file", overrides: options.Overrides));
    }

    [Fact]
    public void Classify_ContextualDangerCannotBeDemotedByToolOverride()
    {
        var options = new ApprovalClassificationOptions(
            new Dictionary<string, ApprovalTier>(StringComparer.OrdinalIgnoreCase)
            {
                ["write_file"] = ApprovalTier.Tier0
            });

        Assert.Equal(
            ApprovalTier.Tier3,
            ApprovalClassificationRegistry.Classify(
                "write_file",
                new Dictionary<string, object?> { ["path"] = "../outside.txt" },
                options.Overrides));
    }

    [Fact]
    public void Classify_KnownExternalMutationCannotBeDemotedByOverride()
    {
        var overrides = new Dictionary<string, ApprovalTier>(StringComparer.OrdinalIgnoreCase)
        {
            ["github_create_issue"] = ApprovalTier.Tier0
        };

        Assert.Equal(
            ApprovalTier.Tier3,
            ApprovalClassificationRegistry.Classify("github_create_issue", overrides: overrides));
    }

    [Fact]
    public void Read_RejectsUnknownTierOverride()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Approvals:ApprovalOverrides:write_file"] = "Tier4"
            })
            .Build();

        Assert.Throws<InvalidOperationException>(() => ApprovalClassificationOptions.Read(configuration));
    }

    [Fact]
    public void Read_RejectsBlankToolNameOverride()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Approvals:ApprovalOverrides: "] = "Tier1"
            })
            .Build();

        Assert.Throws<InvalidOperationException>(() => ApprovalClassificationOptions.Read(configuration));
    }
}
