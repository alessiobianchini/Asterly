using Asterly.Api.Orchestration;

namespace Asterly.Api.Tests;

/// <summary>Issue 377: a message must never be accepted for a run that has already taken its last queued message.</summary>
public sealed class RunRegistryQueueTests
{
    private static Asterly.Api.Data.ChatMessage Message(string text) => new() { Id = Guid.NewGuid(), Content = text, Role = "user" };

    [Fact]
    public void ClosingDrain_TakesWhatIsQueued_AndOnlyClosesWhenNothingWasLeft()
    {
        var registry = new InMemoryRunRegistry();
        var room = Guid.NewGuid();
        var cts = registry.TryRegisterRun(room, replace: false, Guid.NewGuid());
        Assert.NotNull(cts);

        Assert.True(registry.TryEnqueueUserMessage(room, Message("late")));
        var taken = registry.DrainQueuedUserMessages(room, closeIfEmpty: true);

        Assert.Single(taken);
        // Something was taken, so the run goes on and still accepts messages.
        Assert.True(registry.TryEnqueueUserMessage(room, Message("later")));
        Assert.Single(registry.DrainQueuedUserMessages(room, closeIfEmpty: true));
        // Empty drain: the run is closing, so nothing may be queued for it any more.
        Assert.Empty(registry.DrainQueuedUserMessages(room, closeIfEmpty: true));
        Assert.False(registry.TryEnqueueUserMessage(room, Message("too late")));
    }

    [Fact]
    public void ARunThatIsClosing_DoesNotBlockTheNextRun_AndIsNotCancelled()
    {
        var registry = new InMemoryRunRegistry();
        var room = Guid.NewGuid();
        var closing = registry.TryRegisterRun(room, replace: false, Guid.NewGuid())!;
        registry.DrainQueuedUserMessages(room, closeIfEmpty: true);

        var next = registry.TryRegisterRun(room, replace: false, Guid.NewGuid());

        Assert.NotNull(next);
        Assert.False(closing.IsCancellationRequested);
        // The old run finishing must not unregister the new one, and the new one accepts messages again.
        registry.CompleteRun(room, closing);
        Assert.True(registry.IsRunActive(room));
        Assert.True(registry.TryEnqueueUserMessage(room, Message("for the new run")));
    }

    [Fact]
    public void ARunThatIsNotClosing_StillRefusesASecondRun()
    {
        var registry = new InMemoryRunRegistry();
        var room = Guid.NewGuid();
        Assert.NotNull(registry.TryRegisterRun(room, replace: false, Guid.NewGuid()));
        Assert.Null(registry.TryRegisterRun(room, replace: false, Guid.NewGuid()));
    }

    // ---- issue 392: a queued message the run never read must be reported, not silently dropped ------------------

    [Fact]
    public void UnreadQueuedMessages_AreReportedOnceWhileTheRunIsStillActive()
    {
        var registry = new InMemoryRunRegistry();
        var room = Guid.NewGuid();
        var run = Guid.NewGuid();
        registry.TryRegisterRun(room, replace: false, run);
        var first = Message("one");
        var second = Message("two");
        registry.TryEnqueueUserMessage(room, first);
        registry.TryEnqueueUserMessage(room, second);

        Assert.Equal([first.Id, second.Id], registry.TakeUnreadQueuedMessageIds(room, run));
        Assert.Empty(registry.TakeUnreadQueuedMessageIds(room, run));
        // The run is ending: it must not accept more.
        Assert.False(registry.TryEnqueueUserMessage(room, Message("too late")));
    }

    [Fact]
    public void UnreadQueuedMessages_SurviveTheRunBeingCompleted_ForTheConsumerOfItsFinalEvent()
    {
        var registry = new InMemoryRunRegistry();
        var room = Guid.NewGuid();
        var run = Guid.NewGuid();
        var cts = registry.TryRegisterRun(room, replace: false, run)!;
        var queued = Message("left behind");
        registry.TryEnqueueUserMessage(room, queued);

        registry.CompleteRun(room, cts);

        Assert.Equal([queued.Id], registry.TakeUnreadQueuedMessageIds(room, run));
        Assert.Empty(registry.TakeUnreadQueuedMessageIds(room, run));
    }

    [Fact]
    public void AMessageThatWasReadIsNeverReportedAsUnread()
    {
        var registry = new InMemoryRunRegistry();
        var room = Guid.NewGuid();
        var run = Guid.NewGuid();
        var cts = registry.TryRegisterRun(room, replace: false, run)!;
        registry.TryEnqueueUserMessage(room, Message("read"));
        registry.DrainQueuedUserMessages(room);

        registry.CompleteRun(room, cts);

        Assert.Empty(registry.TakeUnreadQueuedMessageIds(room, run));
    }

    [Fact]
    public void ReplacingARun_ReportsWhatTheReplacedRunHadNotRead()
    {
        var registry = new InMemoryRunRegistry();
        var room = Guid.NewGuid();
        var run = Guid.NewGuid();
        registry.TryRegisterRun(room, replace: false, run);
        var queued = Message("orphan");
        registry.TryEnqueueUserMessage(room, queued);

        registry.TryRegisterRun(room, replace: true, Guid.NewGuid());

        Assert.Equal([queued.Id], registry.TakeUnreadQueuedMessageIds(room, run));
    }

    [Fact]
    public void TheFinalEventOfAClosedRun_NeverTakesTheQueueOfTheRunThatTookOver()
    {
        var registry = new InMemoryRunRegistry();
        var room = Guid.NewGuid();
        var closingRun = Guid.NewGuid();
        registry.TryRegisterRun(room, replace: false, closingRun);
        registry.DrainQueuedUserMessages(room, closeIfEmpty: true);
        var nextRun = Guid.NewGuid();
        registry.TryRegisterRun(room, replace: false, nextRun);
        var queued = Message("for the new run");
        Assert.True(registry.TryEnqueueUserMessage(room, queued));

        Assert.Empty(registry.TakeUnreadQueuedMessageIds(room, closingRun));

        Assert.Equal([queued.Id], registry.TakeUnreadQueuedMessageIds(room, nextRun));
    }
}
