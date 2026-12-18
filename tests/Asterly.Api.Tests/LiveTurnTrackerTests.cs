using System.Threading.Channels;
using Asterly.Api.Orchestration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Asterly.Api.Tests;

public class LiveTurnTrackerTests
{
    private static readonly Guid RoomId = Guid.NewGuid();
    private static readonly Guid BotId = Guid.NewGuid();

    private static (LiveTurnTracker Tracker, RunTelemetryWriter Writer) Create()
    {
        var tracker = new LiveTurnTracker();
        var writer = new RunTelemetryWriter(
            Channel.CreateUnbounded<OrchestratorEvent>().Writer, null, NullLogger.Instance, Guid.NewGuid(), null, tracker);
        return (tracker, writer);
    }

    private static BotMessageStartEvent Start(Guid messageId) =>
        new(RoomId, messageId, BotId, "Developer", "bot", "#fff", DateTimeOffset.UtcNow);

    [Fact]
    public void ActiveTurn_AccumulatesTextAndToolCalls()
    {
        var (tracker, writer) = Create();
        var messageId = Guid.NewGuid();

        writer.TryWrite(Start(messageId));
        writer.TryWrite(new BotMessageDeltaEvent(RoomId, messageId, BotId, "Hello ", DateTimeOffset.UtcNow));
        writer.TryWrite(new BotMessageDeltaEvent(RoomId, messageId, BotId, "world", DateTimeOffset.UtcNow));
        writer.TryWrite(new ToolCallStartEvent(RoomId, messageId, "c1", "terminal_exec", DateTimeOffset.UtcNow));
        writer.TryWrite(new ToolCallStartEvent(RoomId, messageId, "c2", "read_file", DateTimeOffset.UtcNow));
        writer.TryWrite(new ToolCallStartEvent(RoomId, messageId, "c3", "terminal_exec", DateTimeOffset.UtcNow));
        writer.TryWrite(new ToolCallEndEvent(RoomId, messageId, "c1", "terminal_exec", DateTimeOffset.UtcNow, "failed", "x"));
        writer.TryWrite(new ToolCallEndEvent(RoomId, messageId, "c3", "terminal_exec", DateTimeOffset.UtcNow, "refused", "blocked"));

        var turn = Assert.IsType<LiveTurn>(tracker.Get(RoomId));
        Assert.Equal("Developer", turn.BotName);
        Assert.Equal("Hello world", turn.Content);
        Assert.Equal(["failed", "running", "refused"], turn.ToolCalls.Select(t => t.Status));
    }

    [Fact]
    public void TurnEnd_ClearsTheSnapshotOnlyForTheSameMessage()
    {
        var (tracker, writer) = Create();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        writer.TryWrite(Start(first));
        writer.TryWrite(Start(second));

        writer.TryWrite(new BotMessageEndEvent(RoomId, first, BotId, "Developer", "late", null, null, DateTimeOffset.UtcNow));
        Assert.Equal(second, tracker.Get(RoomId)?.MessageId);

        writer.TryWrite(new BotMessageEndEvent(RoomId, second, BotId, "Developer", "done", null, null, DateTimeOffset.UtcNow));
        Assert.Null(tracker.Get(RoomId));
    }

    [Fact]
    public void RunEnd_ClearsTheSnapshot()
    {
        var (tracker, writer) = Create();
        writer.TryWrite(Start(Guid.NewGuid()));

        writer.TryWrite(new RunFinishedEvent(RoomId, "Cancelled", 1, DateTimeOffset.UtcNow));

        Assert.Null(tracker.Get(RoomId));
    }

    [Fact]
    public void LongOutput_KeepsOnlyTheTail()
    {
        var (tracker, writer) = Create();
        var messageId = Guid.NewGuid();
        writer.TryWrite(Start(messageId));

        writer.TryWrite(new BotMessageDeltaEvent(RoomId, messageId, BotId, new string('a', LiveTurnTracker.MaxContentChars), DateTimeOffset.UtcNow));
        writer.TryWrite(new BotMessageDeltaEvent(RoomId, messageId, BotId, "END", DateTimeOffset.UtcNow));

        var content = tracker.Get(RoomId)!.Content;
        Assert.Equal(LiveTurnTracker.MaxContentChars, content.Length);
        Assert.EndsWith("END", content);
    }
}
