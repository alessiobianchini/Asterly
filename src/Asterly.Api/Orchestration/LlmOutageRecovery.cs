using System.Collections.Concurrent;
using Asterly.Api.Agents;
using Asterly.Api.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;

namespace Asterly.Api.Orchestration;

/// <summary>Settings for the LLM outage recovery ("Resilience:OutageRecovery:*").</summary>
public sealed record LlmOutageRecoveryOptions(bool Enabled, TimeSpan ProbeInterval, TimeSpan MaxWait, int MaxResumes)
{
    public static LlmOutageRecoveryOptions Read(IConfiguration? configuration)
    {
        var section = configuration?.GetSection("Resilience:OutageRecovery");
        var seconds = section?.GetValue<int?>("ProbeIntervalSeconds") is int s and > 0 ? s : 60;
        var minutes = section?.GetValue<int?>("MaxWaitMinutes") is int m and > 0 ? m : 360;
        var resumes = section?.GetValue<int?>("MaxResumes") is int r and >= 0 ? r : 3;
        return new LlmOutageRecoveryOptions(
            section?.GetValue<bool?>("Enabled") ?? true,
            TimeSpan.FromSeconds(seconds),
            TimeSpan.FromMinutes(minutes),
            resumes);
    }
}

/// <summary>
/// Rooms whose run stopped because the LLM endpoint stayed down after every retry. The recovery service probes the
/// endpoint and starts the room again once it answers.
/// </summary>
public sealed class LlmOutageRegistry(TimeProvider? timeProvider = null, bool enabled = true)
{
    public bool Enabled { get; } = enabled;

    public sealed record Pending(Guid RoomId, DateTimeOffset FirstFailureAt, int Failures, int Resumes, string? BotName = null, bool Refunded = false);

    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly ConcurrentDictionary<Guid, Pending> _pending = new();

    /// <summary>Records a failed run. A room that is already waiting keeps its first-failure time and resume count.</summary>
    /// <param name="botName">The bot that was speaking: the resume addresses it, so mention-only rooms continue (issue 394).</param>
    public void RecordFailure(Guid roomId, string? botName = null) =>
        _pending.AddOrUpdate(
            roomId,
            _ => new Pending(roomId, _time.GetUtcNow(), 1, 0, botName),
            (_, current) => current with { Failures = current.Failures + 1, BotName = botName ?? current.BotName });

    public IReadOnlyList<Pending> Snapshot() => _pending.Values.ToList();

    public bool Remove(Guid roomId) => _pending.TryRemove(roomId, out _);

    /// <summary>
    /// A resume that finished cleanly without a turn (a stale mention, say) does not use up MaxResumes, but only once per
    /// outage: a room that keeps finishing empty must still reach the bound (issue 463).
    /// </summary>
    internal void RefundResume(Guid roomId) =>
        _pending.AddOrUpdate(
            roomId,
            _ => new Pending(roomId, _time.GetUtcNow(), 0, 0, Refunded: true),
            (_, c) => c.Refunded ? c : c with { Resumes = Math.Max(0, c.Resumes - 1), Refunded = true });

    internal void MarkResumed(Guid roomId) =>
        _pending.AddOrUpdate(roomId, _ => new Pending(roomId, _time.GetUtcNow(), 0, 1), (_, c) => c with { Resumes = c.Resumes + 1 });

    internal bool TryGet(Guid roomId, out Pending pending) => _pending.TryGetValue(roomId, out pending!);
}

/// <summary>The probe-and-resume loop; <see cref="TickAsync"/> holds the logic so it can be tested without timers.</summary>
public static class LlmOutageRecovery
{
    /// <summary>Sender stored with the resume prompt, so the transcript does not show it as something the user typed.</summary>
    public const string ResumeSender = "Asterly (automatic resume)";

    public const string ResumeMessage =
        "The LLM endpoint is available again after an outage. Continue the work that was interrupted, from where you stopped.";

    /// <summary>What the room says when recovery stops (issue 1069): why, and what the user can do.</summary>
    private static string GiveUpMessage(LlmOutageRecoveryOptions options, bool waitedTooLong)
    {
        var reason = waitedTooLong
            ? $"the limit of {options.MaxWait.TotalMinutes:0} minutes since the first failure was reached"
            : $"the limit on automatic resumes ({options.MaxResumes}) was reached";
        return $"Automatic recovery from the LLM outage stopped: {reason}. " +
            "Asterly will not resume the interrupted work. Send a message to continue.";
    }

    /// <param name="giveUp">Tells the room that recovery stopped for good; the text says why.</param>
    public static async Task TickAsync(
        LlmOutageRegistry registry,
        LlmOutageRecoveryOptions options,
        TimeProvider time,
        Func<Guid, CancellationToken, Task<bool>> probe,
        Func<Guid, CancellationToken, Task> resume,
        Func<Guid, string, CancellationToken, Task> giveUp,
        ILogger logger,
        CancellationToken ct)
    {
        foreach (var pending in registry.Snapshot())
        {
            var waitedTooLong = time.GetUtcNow() - pending.FirstFailureAt > options.MaxWait;
            if (waitedTooLong || pending.Resumes >= options.MaxResumes)
            {
                registry.Remove(pending.RoomId);
                logger.LogWarning("Giving up automatic recovery for room {RoomId} (resumes {Resumes}).", pending.RoomId, pending.Resumes);
                try
                {
                    await giveUp(pending.RoomId, GiveUpMessage(options, waitedTooLong), ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "Room {RoomId} could not be told that automatic recovery stopped.", pending.RoomId);
                }

                continue;
            }

            bool isAvailable;
            try
            {
                isAvailable = await probe(pending.RoomId, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // A probe that cannot answer (a locked database, for instance) must not stop the host:
                // the room stays pending and is probed again on the next tick.
                logger.LogWarning(ex, "Probing room {RoomId} for automatic recovery failed.", pending.RoomId);
                continue;
            }

            if (!isAvailable)
            {
                continue;
            }

            registry.MarkResumed(pending.RoomId);
            var failuresBefore = registry.TryGet(pending.RoomId, out var marked) ? marked.Failures : 0;
            logger.LogInformation("LLM endpoint is back; resuming room {RoomId}.", pending.RoomId);
            try
            {
                await resume(pending.RoomId, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Resuming room {RoomId} failed.", pending.RoomId);
            }

            // The run records a new failure if the endpoint went down again; otherwise the room is healthy.
            if (registry.TryGet(pending.RoomId, out var after) && after.Failures == failuresBefore)
            {
                registry.Remove(pending.RoomId);
            }
        }
    }
}

public sealed class LlmOutageRecoveryService(
    IServiceScopeFactory scopeFactory,
    LlmOutageRegistry registry,
    IConfiguration configuration,
    ILogger<LlmOutageRecoveryService> logger,
    TimeProvider? timeProvider = null) : BackgroundService
{
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var options = LlmOutageRecoveryOptions.Read(configuration);
        if (!options.Enabled)
        {
            return;
        }

        using var timer = new PeriodicTimer(options.ProbeInterval, _time);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            await LlmOutageRecovery.TickAsync(registry, options, _time, ProbeRoomAsync, ResumeRoomAsync, RecordGiveUpAsync, logger, stoppingToken);
        }
    }

    internal async Task<bool> ProbeRoomAsync(Guid roomId, CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
        var factory = scope.ServiceProvider.GetRequiredService<ILlmClientFactory>();
        var botEndpoints = await db.RoomBots
            .Where(rb => rb.ChatRoomId == roomId)
            .Select(rb => rb.BotDefinition.LlmEndpoint)
            .ToListAsync(ct);
        if (botEndpoints.Count == 0)
        {
            return false;
        }

        // A bot without its own endpoint uses the default one, as the orchestrator does.
        if (botEndpoints.Any(e => e is null))
        {
            var defaultEndpoint = await db.LlmEndpoints
                .OrderByDescending(e => e.IsDefault)
                .FirstOrDefaultAsync(ct);
            if (defaultEndpoint is null)
            {
                return false;
            }

            botEndpoints.Add(defaultEndpoint);
        }

        var endpoints = botEndpoints
            .OfType<LlmEndpoint>()
            .DistinctBy(e => e.Id)
            .ToList();

        foreach (var endpoint in endpoints)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            try
            {
                using var client = factory.CreateClient(endpoint);
                await client.GetResponseAsync(
                    [new Microsoft.Extensions.AI.ChatMessage(ChatRole.User, "ping")],
                    new ChatOptions { ModelId = endpoint.ModelId, MaxOutputTokens = 1 },
                    timeout.Token);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                logger.LogDebug("Endpoint {Endpoint} still unavailable: {Reason}", endpoint.Name, ex.GetType().Name);
                return false;
            }
        }

        return true;
    }

    /// <summary>Role "system" entries are shown to the user but never fed to the model, like the error note of issue 413.</summary>
    internal async Task RecordGiveUpAsync(Guid roomId, string message, CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
        db.ChatMessages.Add(new Data.ChatMessage
        {
            Id = Guid.NewGuid(),
            ChatRoomId = roomId,
            Role = "system",
            SenderName = "Asterly",
            Content = message,
            CreatedAt = _time.GetUtcNow()
        });
        await db.SaveChangesAsync(ct);
    }

    internal async Task ResumeRoomAsync(Guid roomId, CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var orchestrator = scope.ServiceProvider.GetRequiredService<IGroupChatOrchestrator>();
        // Without a mention a mention-only room ends the run at once with zero turns.
        var message = registry.TryGet(roomId, out var pending) && !string.IsNullOrWhiteSpace(pending.BotName)
            ? $"@{pending.BotName} {LlmOutageRecovery.ResumeMessage}"
            : LlmOutageRecovery.ResumeMessage;
        var turns = 0;
        var finished = false;
        await foreach (var ev in orchestrator.RunRoomTurnAsync(roomId, message, ct, senderName: LlmOutageRecovery.ResumeSender))
        {
            if (ev is RunFinishedEvent runFinished)
            {
                turns = runFinished.TurnsCompleted;
                finished = true;
            }
        }

        // Only a clean finish with no turn is refunded: a run that errored again (no RunFinishedEvent) keeps its count.
        if (finished && turns == 0)
        {
            registry.RefundResume(roomId);
        }
    }
}
