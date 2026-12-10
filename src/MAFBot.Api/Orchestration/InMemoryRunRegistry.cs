using System.Collections.Concurrent;

namespace MAFBot.Api.Orchestration;

/// <summary>
/// Result of a Human-in-the-Loop approval decision.
/// </summary>
public sealed record ApprovalResolution(bool Approved, string? Comment, bool Expired = false);

/// <summary>
/// Tracks active room orchestration runs for cancellation and pending HITL approval waiters.
/// </summary>
public sealed class InMemoryRunRegistry
{
    private readonly Lock _runLock = new();
    private readonly Dictionary<Guid, CancellationTokenSource> _activeRuns = new();
    private readonly Dictionary<Guid, Guid> _activeRunIds = new();
    private readonly Dictionary<Guid, List<MAFBot.Api.Data.ChatMessage>> _queuedMessages = new();
    private readonly ConcurrentDictionary<Guid, TaskCompletionSource<ApprovalResolution>> _pendingApprovals = new();

    /// <summary>
    /// Registers a new active run for <paramref name="roomId"/>. When a run is already active it is cancelled and
    /// replaced if <paramref name="replace"/> is true; otherwise nothing changes and null is returned (room busy).
    /// </summary>
    public CancellationTokenSource? TryRegisterRun(Guid roomId, bool replace, Guid runId)
    {
        CancellationTokenSource? previous;
        CancellationTokenSource cts;

        lock (_runLock)
        {
            if (_activeRuns.TryGetValue(roomId, out previous) && !replace)
            {
                return null;
            }

            cts = new CancellationTokenSource();
            _activeRuns[roomId] = cts;
            _activeRunIds[roomId] = runId;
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
    /// Queues an already stored user message for the run active in <paramref name="roomId"/>; false when no run
    /// is active (the caller then starts a run instead). The run takes it at its next turn boundary.
    /// </summary>
    public bool TryEnqueueUserMessage(Guid roomId, MAFBot.Api.Data.ChatMessage message)
    {
        lock (_runLock)
        {
            if (!_activeRuns.ContainsKey(roomId))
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
    public IReadOnlyList<MAFBot.Api.Data.ChatMessage> DrainQueuedUserMessages(Guid roomId)
    {
        lock (_runLock)
        {
            if (!_queuedMessages.Remove(roomId, out var list))
            {
                return [];
            }

            return list;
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
                _activeRunIds.Remove(roomId);
                _queuedMessages.Remove(roomId);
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
