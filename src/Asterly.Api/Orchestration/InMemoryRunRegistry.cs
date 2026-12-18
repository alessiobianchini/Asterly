using System.Collections.Concurrent;

namespace Asterly.Api.Orchestration;

/// <summary>
/// Result of a Human-in-the-Loop approval decision.
/// </summary>
public sealed record ApprovalResolution(bool Approved, string? Comment, bool Expired = false);

/// <summary>
/// Outcome of changing a queued message (issue 553). Kept machine-readable so the client never matches on prose.
/// </summary>
public enum QueuedMessageEditStatus
{
    /// <summary>The queue now holds the new text, or the message was removed.</summary>
    Applied,
    /// <summary>The run took the message: the bots already read it.</summary>
    AlreadyRead,
    /// <summary>The stored text differs from the one the caller started from (a second tab won).</summary>
    Changed,
    /// <summary>Nothing is queued under that id: never queued, already delivered, or the server restarted.</summary>
    NotQueued,
}

/// <summary>
/// Tracks active room orchestration runs for cancellation and pending HITL approval waiters.
/// </summary>
public sealed class InMemoryRunRegistry
{
    private readonly Lock _runLock = new();
    private readonly SemaphoreSlim _runRegistrationGate = new(1, 1);
    private readonly Dictionary<Guid, CancellationTokenSource> _activeRuns = new();
    private readonly Dictionary<Guid, Guid> _activeRunIds = new();
    private readonly Dictionary<Guid, List<Asterly.Api.Data.ChatMessage>> _queuedMessages = new();
    // Queued messages whose run ended (or was replaced) without reading them, until its final event reports them.
    private readonly Dictionary<Guid, (Guid RunId, List<Guid> MessageIds)> _unreadAfterEnd = new();
    // Runs that took their last queued message and are about to end: they accept no more messages.
    private readonly HashSet<Guid> _closingRuns = new();
    private readonly ConcurrentDictionary<Guid, TaskCompletionSource<ApprovalResolution>> _pendingApprovals = new();

    /// <summary>
    /// Registers a new active run for <paramref name="roomId"/>. When a run is already active it is cancelled and
    /// replaced if <paramref name="replace"/> is true; otherwise nothing changes and null is returned (room busy).
    /// </summary>
    public CancellationTokenSource? TryRegisterRun(Guid roomId, bool replace, Guid runId)
    {
        CancellationTokenSource? previous;
        CancellationTokenSource cts;

        _runRegistrationGate.Wait();
        try
        {
            lock (_runLock)
            {
                var found = _activeRuns.TryGetValue(roomId, out previous);
                if (found && _closingRuns.Remove(roomId))
                {
                    // The active run has taken its last message and is ending: the new run takes over without cancelling it
                    // (cancelling would break the old run's final event); its CompleteRun no longer matches and leaves us alone.
                    previous = null;
                }
                else if (found && !replace)
                {
                    return null;
                }

                // What a replaced run had not read stays reportable in its final event; a finished run's leftovers do not.
                _unreadAfterEnd.Remove(roomId);
                if (found && _activeRunIds.TryGetValue(roomId, out var replacedRunId) &&
                    _queuedMessages.Remove(roomId, out var orphaned) && orphaned.Count > 0)
                {
                    _unreadAfterEnd[roomId] = (replacedRunId, [.. orphaned.Select(m => m.Id)]);
                }

                _queuedMessages.Remove(roomId);

                cts = new CancellationTokenSource();
                _activeRuns[roomId] = cts;
                _activeRunIds[roomId] = runId;
            }
        }
        finally
        {
            _runRegistrationGate.Release();
        }

        if (previous is not null)
        {
            try
            {
                previous.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        return cts;
    }

    /// <summary>
    /// Blocks new run registration while retention takes its busy-room snapshot and deletes history. This makes the
    /// snapshot and purge one barrier with run starts, so a run cannot become active in the gap and be missed.
    /// </summary>
    public async Task<T> WithRunRegistrationBarrierAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken ct)
    {
        await _runRegistrationGate.WaitAsync(ct);
        try
        {
            return await action(ct);
        }
        finally
        {
            _runRegistrationGate.Release();
        }
    }

    /// <summary>
    /// Queues an already stored user message for the run active in <paramref name="roomId"/>; false when no run
    /// is active (the caller then starts a run instead). The run takes it at its next turn boundary.
    /// </summary>
    public bool TryEnqueueUserMessage(Guid roomId, Asterly.Api.Data.ChatMessage message)
    {
        lock (_runLock)
        {
            if (!_activeRuns.ContainsKey(roomId) || _closingRuns.Contains(roomId))
            {
                return false;
            }

            if (!_queuedMessages.TryGetValue(roomId, out var list))
            {
                _queuedMessages[roomId] = list = [];
            }

            list.Add(message);
            return true;
        }
    }

    /// <summary>Removes and returns the messages queued for the run of <paramref name="roomId"/>, oldest first.</summary>
    public IReadOnlyList<Asterly.Api.Data.ChatMessage> DrainQueuedUserMessages(Guid roomId, bool closeIfEmpty = false)
    {
        lock (_runLock)
        {
            if (_queuedMessages.Remove(roomId, out var list) && list.Count > 0)
            {
                return list;
            }

            // With closeIfEmpty an empty drain marks the run as closing, atomically with the drain, so no message
            // is accepted for a run that will not read it (the endpoint then starts a new run instead; issue 377).
            if (closeIfEmpty && _activeRuns.ContainsKey(roomId))
            {
                _closingRuns.Add(roomId);
            }

            return [];
        }
    }

    /// <summary>
    /// Replaces the content of a still-queued message, on the very instance the run will read, so the bots see the
    /// new text at their next turn boundary. <paramref name="expectedContent"/> is the lost-update guard: a second
    /// tab that loaded older text cannot overwrite a change it never saw (issue 553).
    /// </summary>
    public QueuedMessageEditStatus TryUpdateQueuedMessage(Guid roomId, Guid messageId, string expectedContent, string newContent)
    {
        lock (_runLock)
        {
            if (FindQueuedMessage(roomId, messageId) is { } queued)
            {
                if (!string.Equals(queued.Content, expectedContent, StringComparison.Ordinal))
                {
                    return QueuedMessageEditStatus.Changed;
                }

                queued.Content = newContent;
                return QueuedMessageEditStatus.Applied;
            }

            return QueuedMessageMiss(roomId, messageId);
        }
    }

    /// <summary>
    /// Drops a still-queued message from the queue, so the run never reads it and its final event cannot report it
    /// as undelivered. Nothing is deleted when the message is not queued anymore (issue 553).
    /// </summary>
    public QueuedMessageEditStatus TryRemoveQueuedMessage(Guid roomId, Guid messageId)
    {
        lock (_runLock)
        {
            if (_queuedMessages.TryGetValue(roomId, out var list) && list.RemoveAll(m => m.Id == messageId) > 0)
            {
                return QueuedMessageEditStatus.Applied;
            }

            return QueuedMessageMiss(roomId, messageId);
        }
    }

    /// <summary>
    /// Why a queued message could not be changed: it was already taken by the run, or it is not in memory at all.
    /// </summary>
    private QueuedMessageEditStatus QueuedMessageMiss(Guid roomId, Guid messageId)
    {
        // Leftovers of a run that ended are reportable as undelivered, not read: the honest answer is "not queued".
        if (_unreadAfterEnd.TryGetValue(roomId, out var ended) && ended.MessageIds.Contains(messageId))
        {
            return QueuedMessageEditStatus.NotQueued;
        }

        return _activeRuns.ContainsKey(roomId)
            ? QueuedMessageEditStatus.AlreadyRead
            : QueuedMessageEditStatus.NotQueued;
    }

    private Asterly.Api.Data.ChatMessage? FindQueuedMessage(Guid roomId, Guid messageId) =>
        _queuedMessages.TryGetValue(roomId, out var list) ? list.Find(m => m.Id == messageId && m.ChatRoomId == roomId) : null;

    /// <summary>
    /// Ids of the queued messages the run of <paramref name="roomId"/> ended without reading (stop, rejection, limit,
    /// error) of the run <paramref name="runId"/>, reported once in that run's final event so the client can say they were not delivered (issue 392).
    /// </summary>
    public IReadOnlyList<Guid> TakeUnreadQueuedMessageIds(Guid roomId, Guid runId)
    {
        lock (_runLock)
        {
            var ids = new List<Guid>();
            if (_unreadAfterEnd.TryGetValue(roomId, out var ended) && ended.RunId == runId)
            {
                _unreadAfterEnd.Remove(roomId);
                ids.AddRange(ended.MessageIds);
            }

            // The run is still registered but is writing its final event: take what is queued and accept no more.
            // Only for that run: a run that took over from a closing one must keep its own queue.
            if (_activeRuns.ContainsKey(roomId) && _activeRunIds.TryGetValue(roomId, out var activeId) && activeId == runId)
            {
                if (_queuedMessages.Remove(roomId, out var queued))
                {
                    ids.AddRange(queued.Select(m => m.Id));
                }

                _closingRuns.Add(roomId);
            }

            return ids;
        }
    }

    /// <summary>The id of the run active in <paramref name="roomId"/>, or null when none is.</summary>
    public Guid? ActiveRunId(Guid roomId)
    {
        lock (_runLock)
        {
            return _activeRunIds.TryGetValue(roomId, out var runId) ? runId : null;
        }
    }

    public int ActiveRunCount
    {
        get
        {
            lock (_runLock)
            {
                return _activeRuns.Count;
            }
        }
    }

    /// <summary>
    /// Returns true if an active orchestration run is currently executing for <paramref name="roomId"/>.
    /// </summary>
    public bool IsRunActive(Guid roomId)
    {
        lock (_runLock)
        {
            return _activeRuns.ContainsKey(roomId);
        }
    }

    /// <summary>
    /// Cancels the active run for <paramref name="roomId"/> if one is running.
    /// </summary>
    public bool CancelRun(Guid roomId)
    {
        lock (_runLock)
        {
            if (_activeRuns.TryGetValue(roomId, out var cts))
            {
                try
                {
                    cts.Cancel();
                    return true;
                }
                catch (ObjectDisposedException)
                {
                    return false;
                }
            }

            return false;
        }
    }

    /// <summary>
    /// Cancels all active orchestration runs (used during graceful host shutdown).
    /// </summary>
    public void CancelAllRuns()
    {
        List<CancellationTokenSource> runs;
        lock (_runLock)
        {
            runs = _activeRuns.Values.ToList();
        }

        foreach (var cts in runs)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Ignore already-disposed runs.
            }
        }
    }

    /// <summary>
    /// Unregisters and disposes the run's <see cref="CancellationTokenSource"/> when the run finishes.
    /// </summary>
    public void CompleteRun(Guid roomId, CancellationTokenSource cts)
    {
        lock (_runLock)
        {
            if (_activeRuns.TryGetValue(roomId, out var current) && ReferenceEquals(current, cts))
            {
                _activeRuns.Remove(roomId);
                Guid? endedRunId = _activeRunIds.Remove(roomId, out var endedId) ? endedId : null;
                if (_queuedMessages.Remove(roomId, out var unread) && unread.Count > 0 && endedRunId is { } runId)
                {
                    _unreadAfterEnd[roomId] = (runId, [.. unread.Select(m => m.Id)]);
                }

                _closingRuns.Remove(roomId);
            }

            cts.Dispose();
        }
    }

    /// <summary>
    /// Creates and registers an awaitable completion source for a pending HITL approval.
    /// </summary>
    public TaskCompletionSource<ApprovalResolution> RegisterApproval(Guid approvalId)
    {
        var tcs = new TaskCompletionSource<ApprovalResolution>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingApprovals[approvalId] = tcs;
        return tcs;
    }

    /// <summary>
    /// Returns true if an active waiter is registered for <paramref name="approvalId"/>.
    /// </summary>
    public bool HasPendingApproval(Guid approvalId) => _pendingApprovals.ContainsKey(approvalId);

    /// <summary>
    /// Resolves a pending HITL approval waiter if it is currently active in memory.
    /// </summary>
    public bool TryResolveApproval(Guid approvalId, bool approved, string? comment)
    {
        if (_pendingApprovals.TryRemove(approvalId, out var tcs))
        {
            return tcs.TrySetResult(new ApprovalResolution(approved, comment));
        }

        return false;
    }

    /// <summary>
    /// Removes and cancels a pending HITL approval waiter (e.g., on run cancellation).
    /// </summary>
    public void RemoveApproval(Guid approvalId)
    {
        if (_pendingApprovals.TryRemove(approvalId, out var tcs))
        {
            tcs.TrySetCanceled();
        }
    }
}
