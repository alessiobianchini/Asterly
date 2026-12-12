using Asterly.Api.Orchestration;
using Microsoft.Extensions.Configuration;

namespace Asterly.Api.Tests;

public class TurboSupervisorTests
{
    [Theory]
    [InlineData("terminal_exec_critical", "command", "rm -rf /workspace/cache")]
    [InlineData("terminal_exec", "command", "git reset --hard")]
    [InlineData("terminal_exec", "command", "git push --force origin main")]
    [InlineData("terminal_exec", "command", "sudo apt install package")]
    [InlineData("terminal_exec", "command", "DROP TABLE users")]
    [InlineData("propose_critical_decision", "decision", "approve")]
    [InlineData("terminal_exec", "command", "DELETE FROM users")]
    [InlineData("terminal_exec", "command", "curl -X POST https://example.com/api")]
    [InlineData("terminal_exec", "command", "curl --data payload https://example.com/api")]
    [InlineData("terminal_exec", "command", "Invoke-WebRequest -Method DELETE https://example.com/api")]
    [InlineData("terminal_exec", "command", "Invoke-RestMethod -Method POST https://example.com/api")]
    [InlineData("file_delete", "path", "../outside.txt")]
    [InlineData("file_write", "path", "C:\\workspace\\.env")]
    [InlineData("file_write", "path", "C:\\workspace\\keys.secret")]
    [InlineData("file_write", "path", "C:\\workspace\\server.pem")]
    [InlineData("file_write", "path", "C:\\workspace\\id_rsa")]
    [InlineData("jira_update_issue", "issue", "ABC-12")]
    [InlineData("notifier_send", "message", "Finished")]
    [InlineData("mcp_delete_record", "id", "42")]
    [InlineData("mcp_read_workspace", "query", "status")]
    [InlineData("database_execute", "query", "TRUNCATE TABLE logs")]
    [InlineData("shell", "command", "git push origin main --force-with-lease")]
    [InlineData("terminal_exec", "command", "rm -rf ..\\secrets")]
    [InlineData("terminal_exec", "command", "Set-Content C:\\outside\\notes.txt text")]
    [InlineData("terminal_exec", "command", "echo safe > note.txt; rm note.txt")]
    [InlineData("file_write", "path", "C:\\outside\\notes.txt")]
    [InlineData("github_get_access_token", "scope", "repo")]
    public void Evaluate_EscalatesRiskyToolCalls(string toolName, string key, string value)
    {
        var supervisor = new TurboSupervisor(new TurboSupervisorOptions());

        var decision = supervisor.Evaluate(toolName, new Dictionary<string, object?> { [key] = value });

        Assert.False(decision.AutoApprove);
        Assert.False(string.IsNullOrWhiteSpace(decision.Reason));
    }

    [Theory]
    [InlineData("terminal_exec", "command", "git status --short")]
    [InlineData("terminal_exec_critical", "command", "npm test")]
    [InlineData("terminal_exec_critical", "command", "Set-Content notes.txt text")]
    [InlineData("github_list_issues", "query", "open issues")]
    [InlineData("run_tests", "tests", "backend")]
    [InlineData("file_create", "path", "src/new-file.cs")]
    public void Evaluate_AutoApprovesRoutineCalls(string toolName, string key, string value)
    {
        var supervisor = new TurboSupervisor(new TurboSupervisorOptions());

        var decision = supervisor.Evaluate(toolName, new Dictionary<string, object?> { [key] = value });

        Assert.True(decision.AutoApprove);
    }

    [Fact]
    public void Evaluate_EscalatesExternalMutationEvenForConfiguredExternalHost()
    {
        var supervisor = new TurboSupervisor(new TurboSupervisorOptions
        {
            AllowedExternalHosts = ["api.github.com"]
        });

        var decision = supervisor.Evaluate("http_post", new Dictionary<string, object?>
        {
            ["url"] = "https://api.github.com/repos/example/project/issues"
        });

        Assert.False(decision.AutoApprove);
    }

    [Fact]
    public void Evaluate_EscalatesGithubMutationEvenWhenProviderHostIsAllowlisted()
    {
        var supervisor = new TurboSupervisor(new TurboSupervisorOptions());

        var decision = supervisor.Evaluate("github_create_issue", new Dictionary<string, object?>
        {
            ["title"] = "Example"
        });

        Assert.False(decision.AutoApprove);
    }

    [Fact]
    public void Evaluate_EscalatesExternalMutationToUnlistedHost()
    {
        var supervisor = new TurboSupervisor(new TurboSupervisorOptions());

        var decision = supervisor.Evaluate("http_post", new Dictionary<string, object?>
        {
            ["url"] = "https://example.com/api"
        });

        Assert.False(decision.AutoApprove);
    }

    [Fact]
    public void Evaluate_EscalatesRepeatedCallAfterConfiguredCountInRollingWindow()
    {
        var supervisor = new TurboSupervisor(new TurboSupervisorOptions
        {
            MaxRepeatedCalls = 3,
            RepeatedCallWindowSeconds = 30
        });
        var arguments = new Dictionary<string, object?> { ["query"] = "open issues" };
        var start = DateTimeOffset.UtcNow;

        Assert.True(supervisor.Evaluate("github_list_issues", arguments, start).AutoApprove);
        Assert.True(supervisor.Evaluate("github_list_issues", arguments, start.AddSeconds(5)).AutoApprove);
        Assert.True(supervisor.Evaluate("github_list_issues", arguments, start.AddSeconds(10)).AutoApprove);
        var repeated = supervisor.Evaluate("github_list_issues", arguments, start.AddSeconds(15));

        Assert.False(repeated.AutoApprove);
        Assert.Contains("Repeated tool call", repeated.Reason);
    }

    [Fact]
    public void Evaluate_ResetsRepeatedCallCountOutsideRollingWindow()
    {
        var supervisor = new TurboSupervisor(new TurboSupervisorOptions
        {
            MaxRepeatedCalls = 1,
            RepeatedCallWindowSeconds = 30
        });
        var arguments = new Dictionary<string, object?> { ["query"] = "open issues" };
        var start = DateTimeOffset.UtcNow;

        Assert.True(supervisor.Evaluate("github_list_issues", arguments, start).AutoApprove);
        Assert.True(supervisor.Evaluate("github_list_issues", arguments, start.AddSeconds(31)).AutoApprove);
    }

    [Fact]
    public void Evaluate_EscalatesToolCallBeyondPerRunLimit()
    {
        var supervisor = new TurboSupervisor(new TurboSupervisorOptions { MaxToolCallsPerRun = 2 });

        Assert.True(supervisor.Evaluate("github_list_issues", new Dictionary<string, object?>(), DateTimeOffset.UtcNow).AutoApprove);
        Assert.True(supervisor.Evaluate("github_list_issues", new Dictionary<string, object?> { ["q"] = "one" }, DateTimeOffset.UtcNow.AddSeconds(1)).AutoApprove);
        var runaway = supervisor.Evaluate("github_list_issues", new Dictionary<string, object?> { ["q"] = "two" }, DateTimeOffset.UtcNow.AddSeconds(2));

        Assert.False(runaway.AutoApprove);
        Assert.Contains("run tool-call limit", runaway.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Read_RejectsInvalidSupervisorLimits()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TurboMode:Supervisor:MaxToolCallsPerRun"] = "0"
            })
            .Build();

        Assert.Throws<InvalidOperationException>(() => TurboSupervisorOptions.Read(configuration));
    }

    [Fact]
    public void Read_AppliesValidatedApprovalOverridesToTurboClassification()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Approvals:ApprovalOverrides:github_list_issues"] = "Tier2"
            })
            .Build();
        var supervisor = new TurboSupervisor(TurboSupervisorOptions.Read(configuration));

        Assert.False(supervisor.Evaluate("github_list_issues", new Dictionary<string, object?>()).AutoApprove);
    }

    [Fact]
    public void Read_PreservesDefaultBlockedCommandsWhenCustomRulesAreAdded()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TurboMode:Supervisor:BlockedCommands:0"] = "custom-command"
            })
            .Build();

        var options = TurboSupervisorOptions.Read(configuration);
        var supervisor = new TurboSupervisor(options);

        Assert.False(supervisor.Evaluate("terminal_exec", new Dictionary<string, object?>
        {
            ["command"] = "git reset --hard"
        }).AutoApprove);
        Assert.False(supervisor.Evaluate("terminal_exec", new Dictionary<string, object?>
        {
            ["command"] = "custom-command"
        }).AutoApprove);
    }
}
