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

    [Fact]
    public void Merely_quoting_an_issue_link_is_not_flagged()
    {
        Assert.Null(GroupChatOrchestrator.UnverifiedToolClaimNotice(
            "See https://github.com/acme/app/issues/3 for details.",
            []));
    }
}
