using Asterly.Api.Orchestration;

namespace Asterly.Api.Tests;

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
    [InlineData("Both issues filed.")]
    [InlineData("Two new issues have been created.")]
    [InlineData("IDLE: audit done; created #1066 (sev-high) and #1067.")]
    [InlineData("**Filed #1028** so the flaky test is tracked.")]
    [InlineData("- **Issue created: #1063** `fix(audit): title`")]
    public void Issue_claims_by_number_or_count_need_a_tool_that_can_create_one(string content)
    {
        Assert.NotNull(GroupChatOrchestrator.UnverifiedToolClaimNotice(content, []));
        // Reading files does not create an issue; "gh issue create" through the gated terminal does.
        Assert.NotNull(GroupChatOrchestrator.UnverifiedToolClaimNotice(content, [new TurnToolCall("c1", "terminal_exec", "done", null)]));
        Assert.Null(GroupChatOrchestrator.UnverifiedToolClaimNotice(content, [new TurnToolCall("c1", "github_create_issue", "done", null)]));
        Assert.Null(GroupChatOrchestrator.UnverifiedToolClaimNotice(content, [new TurnToolCall("c1", "terminal_exec_critical", "done", null)]));
    }

    [Theory]
    [InlineData("No issues filed.")]
    [InlineData("0 issues created, nothing to report.")]
    [InlineData("Take the issues filed by the audit room first.")]
    [InlineData("Fixed #1063 and opened the PR for review.")]
    [InlineData("See #1066 and #1067.")]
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

    [Theory]
    [InlineData("All tests pass.")]
    [InlineData("Tests are green and the build succeeded.")]
    [InlineData("I merged the PR into main.")]
    [InlineData("PR #12 has been merged.")]
    [InlineData("I pushed the branch to origin.")]
    [InlineData("Tutti i test passano.")]
    public void Completion_claims_need_a_completed_verification_run(string content)
    {
        Assert.NotNull(GroupChatOrchestrator.UnverifiedToolClaimNotice(content, []));
        Assert.Null(GroupChatOrchestrator.UnverifiedToolClaimNotice(
            content,
            [new TurnToolCall("c1", "room_edit_file", "done", null), new TurnToolCall("c2", "terminal_exec", "done", null)]));
    }

    [Fact]
    public void A_verification_run_before_the_last_edit_does_not_verify_a_completion_claim()
    {
        var notice = GroupChatOrchestrator.UnverifiedToolClaimNotice(
            "Fixed the bug, all tests pass.",
            [
                new TurnToolCall("c1", "terminal_exec", "done", null),
                new TurnToolCall("c2", "room_write_file", "done", null),
            ]);

        Assert.NotNull(notice);
        Assert.Contains("after the last file edit", notice);
    }

    [Theory]
    [InlineData("Once the tests pass we can merge.")]
    [InlineData("Please run the tests before the PR is merged?")]
    public void Conditional_completion_wording_is_not_flagged(string content)
    {
        Assert.Null(GroupChatOrchestrator.UnverifiedToolClaimNotice(content, []));
    }

    [Fact]
    public void Speaker_selector_is_told_to_reject_unverified_completion_claims()
    {
        var notice = GroupChatOrchestrator.UnverifiedToolClaimNotice("All tests pass.", [])!;
        var prompt = SpeakerSelector.BuildSelectorPrompt(
            [new Asterly.Api.Data.BotDefinition { Name = "QAEngineer" }],
            [new Asterly.Api.Data.ChatMessage { Role = "assistant", SenderName = "Developer", Content = $"All tests pass.\n\n{notice}" }]);

        Assert.Contains(GroupChatOrchestrator.UnverifiedClaimMarker, notice);
        Assert.Contains($"NEVER reply DONE when the most recent bot message contains \"{GroupChatOrchestrator.UnverifiedClaimMarker}\"", prompt);
    }
}
