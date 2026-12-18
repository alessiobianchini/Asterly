using System.Collections.Concurrent;

namespace Asterly.Api.Orchestration;

public sealed record LiveToolCall(string Id, string Name, string Status);

/// <summary>The bot turn being streamed right now in a room: who is speaking and what was produced so far.</summary>
public sealed record LiveTurn(
    Guid MessageId,
    Guid BotId,
    string BotName,
    string AvatarIcon,
    string AvatarColor,
    string Content,
    IReadOnlyList<LiveToolCall> ToolCalls,
    DateTimeOffset StartedAt);

/// <summary>
/// Remembers the partial output of the turn that is streaming in each room, so a client that reloads or opens the
/// room mid-run can show the active agent and what it has written so far instead of an empty transcript.
/// Fed by <see cref="RunTelemetryWriter"/>; the state is dropped when the turn or the run ends.
/// </summary>
public sealed class LiveTurnTracker
{
    /// <summary>Upper bound of the partial text kept per turn (the tail is kept).</summary>
    public const int MaxContentChars = 20_000;

    private readonly ConcurrentDictionary<Guid, LiveTurn> _turns = new();

    public LiveTurn? Get(Guid roomId) => _turns.TryGetValue(roomId, out var turn) ? turn : null;

    public void Observe(OrchestratorEvent item)
    {
        switch (item)
        {
            case BotMessageStartEvent start:
                _turns[start.RoomId] = new LiveTurn(
                    start.MessageId, start.BotId, start.BotName, start.AvatarIcon, start.AvatarColor, string.Empty, [], start.Timestamp);
                break;
            case BotMessageDeltaEvent delta:
                Update(delta.RoomId, delta.MessageId, turn =>
                {
                    var content = turn.Content + delta.Delta;
                    return turn with { Content = content.Length > MaxContentChars ? content[^MaxContentChars..] : content };
                });
                break;
            case ToolCallStartEvent toolStart:
                Update(toolStart.RoomId, toolStart.ParentMessageId, turn => turn with
                {
                    ToolCalls = [.. turn.ToolCalls.Where(t => t.Id != toolStart.ToolCallId), new LiveToolCall(toolStart.ToolCallId, toolStart.ToolCallName, "running")]
                });
                break;
            case ToolCallEndEvent toolEnd:
                Update(toolEnd.RoomId, toolEnd.ParentMessageId, turn => turn with
                {
                    ToolCalls = [.. turn.ToolCalls.Select(t => t.Id == toolEnd.ToolCallId
                        ? t with { Status = toolEnd.Status is "failed" or "refused" ? toolEnd.Status : "done" }
                        : t)]
                });
                break;
            case BotMessageEndEvent end:
                if (_turns.TryGetValue(end.RoomId, out var current) && current.MessageId == end.MessageId)
                {
                    _turns.TryRemove(end.RoomId, out _);
                }

                break;
            case RunFinishedEvent or RunErrorEvent:
                _turns.TryRemove(item.RoomId, out _);
                break;
        }
    }

    private void Update(Guid roomId, Guid messageId, Func<LiveTurn, LiveTurn> change)
    {
        while (_turns.TryGetValue(roomId, out var turn) && turn.MessageId == messageId)
        {
            if (_turns.TryUpdate(roomId, change(turn), turn))
            {
                return;
            }
        }
    }
}
