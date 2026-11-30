using MAFBot.Api.Orchestration;

namespace MAFBot.Api.Tests;

public class UnverifiedToolClaimTests
{
    [Fact]
    public void Claim_without_tool_call_gets_a_warning()
    {
        var notice = GroupChatOrchestrator.UnverifiedToolClaimNotice(
            "Created issue 12: https://github.com/acme/app/issues/12",
            []);

        Assert.NotNull(notice);
        Assert.Contains("not verified", notice);
    }

    [Fact]
    public void Claim_with_completed_tool_call_is_not_flagged()
    {
        var notice = GroupChatOrchestrator.UnverifiedToolClaimNotice(
            "Created issue 12: https://github.com/acme/app/issues/12",
            [new TurnToolCall("c1", "github_create_issue", "done", null)]);

        Assert.Null(notice);
    }

    [Fact]
    public void Failed_tool_call_does_not_verify_the_claim()
    {
        var notice = GroupChatOrchestrator.UnverifiedToolClaimNotice(
            "Created issue 12.",
            [new TurnToolCall("c1", "github_create_issue", "failed", "boom")]);

        Assert.NotNull(notice);
    }

    [Fact]
    public void Plain_text_without_issue_claims_is_ignored()
    {
        Assert.Null(GroupChatOrchestrator.UnverifiedToolClaimNotice("No issues to report.", []));
    }

    [Theory]
    [InlineData("Done: I created Jira issue PROJ-42 for the login bug.", "jira_create_issue")]
    [InlineData("Opened PROJ-42 in Jira.", "jira_create_issue")]
    [InlineData("I created work item #314 in Azure DevOps.", "devops_create_work_item")]
    [InlineData("I filed a new ticket for it.", "jira_create_issue")]
    [InlineData("I sent the notification to the team webhook.", "notify_webhook")]
    [InlineData("Ho inviato la notifica al canale.", "notify_webhook")]
    [InlineData("I ran `git status` and the tree is clean.", "terminal_exec")]
    [InlineData("I executed the command and it printed OK.", "terminal_exec_critical")]
    [InlineData("The build finished with exit code 0.", "cli_run_agent")]
    public void Claims_beyond_github_need_a_matching_completed_tool(string content, string verifyingTool)
    {
        var unverified = GroupChatOrchestrator.UnverifiedToolClaimNotice(content, []);
        var failed = GroupChatOrchestrator.UnverifiedToolClaimNotice(content, [new TurnToolCall("c1", verifyingTool, "failed", "boom")]);
        var verified = GroupChatOrchestrator.UnverifiedToolClaimNotice(content, [new TurnToolCall("c1", verifyingTool, "done", null)]);

        Assert.NotNull(unverified);
        Assert.Contains("not verified", unverified);
        Assert.NotNull(failed);
        Assert.Null(verified);
    }

    [Fact]
    public void A_tool_from_another_family_does_not_verify_the_claim()
    {
        var notice = GroupChatOrchestrator.UnverifiedToolClaimNotice(
            "I sent the notification to the team webhook.",
            [new TurnToolCall("c1", "terminal_exec", "done", null)]);

        Assert.NotNull(notice);
        Assert.Contains("notify_webhook", notice);
    }

    [Fact]
    public void Each_unverified_claim_type_is_named()
    {
        var notice = GroupChatOrchestrator.UnverifiedToolClaimNotice(
            "I created Jira issue PROJ-1 and I sent the notification.",
            [new TurnToolCall("c1", "jira_create_issue", "done", null)]);

        Assert.NotNull(notice);
        Assert.Contains("notify_webhook", notice);
        Assert.DoesNotContain("jira_create_issue", notice);
    }

    [Theory]
    [InlineData("See PROJ-42 for the background.")]
    [InlineData("I ran into a problem with the config.")]
    [InlineData("You could send a notification once it is merged.")]
    [InlineData("Run `git status` to check.")]
    public void Ordinary_text_is_not_flagged(string content)
    {
        Assert.Null(GroupChatOrchestrator.UnverifiedToolClaimNotice(content, []));
    }

    [Fact]
    public void Merely_quoting_an_issue_link_is_not_flagged()
    {
        Assert.Null(GroupChatOrchestrator.UnverifiedToolClaimNotice(
            "See https://github.com/acme/app/issues/3 for details.",
            []));
    }
}
