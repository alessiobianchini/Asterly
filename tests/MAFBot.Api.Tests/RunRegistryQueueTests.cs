using MAFBot.Api.Orchestration;

namespace MAFBot.Api.Tests;

/// <summary>Issue 377: a message must never be accepted for a run that has already taken its last queued message.</summary>
public sealed class RunRegistryQueueTests
{
    private static MAFBot.Api.Data.ChatMessage Message(string text) => new() { Id = Guid.NewGuid(), Content = text, Role = "user" };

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
}
