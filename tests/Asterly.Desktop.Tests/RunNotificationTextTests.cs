using Asterly.Api.Orchestration;
using Xunit;

namespace Asterly.Desktop.Tests;

public class RunNotificationTextTests
{
    [Fact]
    public void ReplyThatNeedsTheUser_ShowsTheRequestAndNotTheTextBeforeIt()
    {
        var reply = new BotMessageEndEvent(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "ProductOwner",
            "Checked the backlog first.\n\nNEEDS-USER: approve the release", null, null, DateTimeOffset.UtcNow);

        Assert.Equal(
            ("Your input is needed: MAFBot", "ProductOwner: approve the release", true),
            RunNotificationText.For(reply, "MAFBot"));
    }

    [Fact]
    public void FailedRun_ShowsWhyItStopped() =>
        Assert.Equal(
            ("Run stopped: MAFBot", "No LLM endpoint is configured.", true),
            RunNotificationText.For(
                new RunErrorEvent(Guid.NewGuid(), "No LLM endpoint is configured.", DateTimeOffset.UtcNow), "MAFBot"));

    [Fact]
    public void FinishedRun_ShowsItsReasonAndAsksForNothing() =>
        Assert.Equal(
            ("Run finished: MAFBot", "Done", false),
            RunNotificationText.For(new RunFinishedEvent(Guid.NewGuid(), "Done", 1, DateTimeOffset.UtcNow), "MAFBot"));
}
