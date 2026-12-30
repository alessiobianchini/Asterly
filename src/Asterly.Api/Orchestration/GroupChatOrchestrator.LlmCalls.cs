using System.Runtime.CompilerServices;
using Asterly.Api.Agents;
using Asterly.Api.Data;
using Asterly.Api.Plugins;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Asterly.Api.Orchestration;

// Model calls of the orchestrator (moved verbatim out of GroupChatOrchestrator.cs by #988): one streamed round with its
// retries and timeouts, the Tier 3 review of a Turbo Mode call, and how a failed call is classified.
public sealed partial class GroupChatOrchestrator
{
    /// <summary>
    /// Streams one LLM round. Transient failures (429, 5xx, timeouts, network errors) are retried with Retry-After or
    /// exponential backoff with jitter, up to <see cref="ResilienceOptions.MaxAttempts"/>, but only while nothing has
    /// been received yet: once a token or a tool call arrives, a retry could repeat visible text or a tool with side
    /// effects. Before the first response the wait is bounded by <see cref="ResilienceOptions.ResponseTimeout"/>; after
    /// it, each wait for the next update by <see cref="ResilienceOptions.StreamIdleTimeout"/> (paused while a tool runs,
    /// and not counting the time the caller spends on an update). Stop (<paramref name="runCt"/>) cancels a backoff
    /// immediately. Failures surface as <see cref="LlmCallException"/> with a message meant for the user.
    /// </summary>
    private static async IAsyncEnumerable<AgentResponseUpdate> StreamWithRetryAsync(
        Func<int, CancellationToken, Task<IAsyncEnumerable<AgentResponseUpdate>>> startAttempt,
        bool allowRetry,
        string endpointName,
        LlmCallPolicy policy,
        [EnumeratorCancellation] CancellationToken runCt)
    {
        var options = policy.Options;
        for (var attempt = 1; ; attempt++)
        {
            policy.Metrics?.LlmAttempt();
            using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(runCt);
            attemptCts.CancelAfter(options.ResponseTimeout);
            var started = false;
            var runningTools = 0;
            Exception? error = null;

            var enumerator = (await startAttempt(attempt, attemptCts.Token)).GetAsyncEnumerator(attemptCts.Token);
            try
            {
                while (true)
                {
                    if (started && runningTools == 0)
                    {
                        attemptCts.CancelAfter(options.StreamIdleTimeout);
                    }

                    try
                    {
                        if (!await enumerator.MoveNextAsync())
                        {
                            yield break;
                        }
                    }
                    catch (Exception ex) when (!runCt.IsCancellationRequested)
                    {
                        error = ex;
                        break;
                    }

                    var update = enumerator.Current;
                    started |= IsFirstResponse(update);
                    if (started)
                    {
                        attemptCts.CancelAfter(Timeout.InfiniteTimeSpan);
                        foreach (var content in update.Contents)
                        {
                            runningTools += content switch
                            {
                                FunctionCallContent => 1,
                                FunctionResultContent when runningTools > 0 => -1,
                                _ => 0
                            };
                        }
                    }

                    yield return update;
                }
            }
            finally
            {
                await enumerator.DisposeAsync();
            }

            // The loop only gets here after catching an exception.
            var failedWith = error!;
            var timedOut = failedWith is OperationCanceledException && attemptCts.IsCancellationRequested;
            if (started && timedOut)
            {
                policy.Metrics?.LlmTimeout();
                throw new LlmCallException(
                    $"LLM endpoint '{endpointName}' stopped sending data for {LlmResilience.FormatDelay(options.StreamIdleTimeout)}; the turn was stopped.",
                    failedWith);
            }

            var wait = await LlmResilience.PrepareRetryAsync(
                failedWith, timedOut, canRetry: allowRetry && !started, attempt, endpointName, policy, runCt);
            await Task.Delay(wait, runCt);
        }

        static bool IsFirstResponse(AgentResponseUpdate update) =>
            !string.IsNullOrEmpty(update.Text) ||
            update.Contents.Any(c => c is not UsageContent && c is not TextContent { Text: null or "" });
    }

    /// <summary>
    /// Asks the Tier 3 supervisor agent about an escalated Turbo Mode call. Outcome is "allow" or "escalate" from the
    /// agent, or "timeout" / "error" (both escalate): only an explicit, in-time allow skips human approval.
    /// </summary>
    private static async Task<(string Outcome, string Reason)> ReviewTier3Async(
        ITier3Supervisor supervisor,
        Tier3Review review,
        LlmEndpoint endpoint,
        RunTokenMeter tokenMeter,
        TimeSpan timeout,
        CancellationToken runCt)
    {
        using var reviewCts = CancellationTokenSource.CreateLinkedTokenSource(runCt);
        reviewCts.CancelAfter(timeout);
        try
        {
            // WaitAsync also bounds an implementation that ignores its token.
            var verdict = await supervisor.ReviewAsync(review, endpoint, tokenMeter, reviewCts.Token).WaitAsync(timeout, runCt);
            return (verdict.Allow ? "allow" : "escalate", verdict.Reason);
        }
        catch (Exception ex) when (ex is TimeoutException || (ex is OperationCanceledException && !runCt.IsCancellationRequested))
        {
            return ("timeout", $"No answer within {timeout.TotalSeconds:0.###} s; escalating to human approval.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ("error", $"{SecretRedactor.Redact(ex.Message)}; escalating to human approval.");
        }
    }

    // Same classification the retry policy uses; a timeout surfaces as a cancellation of the attempt.
    // An endpoint that refuses connections stays down for the whole watchdog window: resuming only repeats the
    // retries (about 96 s in all) before the same error. It fails after the first set of retries instead (issue 411).
    private static bool IsConnectionFailure(LlmCallException ex) =>
        ex.InnerException is { } inner && LlmResilience.Classify(inner)?.Reason == "unreachable";

    private static bool IsTransientLlmFailure(LlmCallException ex) =>
        ex.InnerException is OperationCanceledException ||
        (ex.InnerException is { } inner && LlmResilience.Classify(inner) is not null);
}
