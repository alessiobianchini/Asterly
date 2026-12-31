using System.ClientModel;
using Microsoft.Extensions.AI;

namespace Asterly.Api.Orchestration;

/// <summary>
/// LLM call resilience settings ("Resilience:*"). Connect and response timeouts are separate: the connect timeout
/// bounds opening the TCP/TLS connection, the response timeout bounds the wait for the first streamed update.
/// </summary>
public sealed record ResilienceOptions(
    TimeSpan ConnectTimeout,
    TimeSpan ResponseTimeout,
    int MaxAttempts,
    TimeSpan BaseDelay,
    TimeSpan MaxRetryDelay,
    TimeSpan StreamIdleTimeout)
{
    public static ResilienceOptions Read(IConfiguration? configuration) => new(
        Seconds(configuration, "Resilience:ConnectTimeoutSeconds", 10),
        Seconds(configuration, "Resilience:ResponseTimeoutSeconds", 120),
        configuration?.GetValue<int?>("Resilience:MaxAttempts") is int attempts and > 0 ? Math.Min(attempts, 10) : 3,
        TimeSpan.FromMilliseconds(configuration?.GetValue<int?>("Resilience:BaseDelayMilliseconds") is int ms and >= 0 ? ms : 1000),
        Seconds(configuration, "Resilience:MaxRetryDelaySeconds", 30),
        Seconds(configuration, "Resilience:StreamIdleTimeoutSeconds", 300));

    private static TimeSpan Seconds(IConfiguration? configuration, string key, double fallback) =>
        TimeSpan.FromSeconds(configuration?.GetValue<double?>(key) is double value and > 0 ? value : fallback);
}

/// <summary>A transient LLM failure: <see cref="Reason"/> is "rate_limited", "server_error", "unreachable" or "timeout".</summary>
public sealed record LlmFailure(string Reason, int? StatusCode, TimeSpan? RetryAfter);

/// <summary>Raised when an LLM call fails for good; the message is safe to show to the user.</summary>
public sealed class LlmCallException(string message, Exception inner) : Exception(message, inner);

/// <summary>
/// What an LLM call needs to apply the retry policy: options, metrics, a logger and an optional callback that
/// reports each retry to the user (e.g. an orchestrator status event).
/// </summary>
public sealed record LlmCallPolicy(
    ResilienceOptions Options,
    AsterlyMetrics? Metrics,
    ILogger Logger,
    Func<string, CancellationToken, ValueTask>? OnRetry = null)
{
    public static LlmCallPolicy Default { get; } =
        new(ResilienceOptions.Read(null), null, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
}

public static class LlmResilience
{
    /// <summary>Exception.Data key under which provider clients store the Retry-After delay.</summary>
    public const string RetryAfterDataKey = "Asterly.RetryAfter";

    /// <summary>Returns the transient failure, or null when retrying cannot help (4xx other than 408/429, bugs).</summary>
    public static LlmFailure? Classify(Exception ex)
    {
        // An administrator's refusal is final, not an outage: it is neither retried nor parked for recovery, however the
        // SDK or the HTTP stack wrapped it.
        if (IsPolicyRefusal(ex))
        {
            return null;
        }

        var retryAfter = ex.Data[RetryAfterDataKey] as TimeSpan?;
        switch (ex)
        {
            case HttpRequestException { StatusCode: { } status }:
                return ByStatus((int)status, retryAfter);
            case HttpRequestException:
            // Issue 1084: a connection lost while the response body is read. Any other I/O error is not the network's.
            case HttpIOException:
            case IOException { InnerException: System.Net.Sockets.SocketException }:
                return new LlmFailure("unreachable", null, null);
            case ClientResultException result:
                var response = result.GetRawResponse();
                if (response is null || result.Status == 0)
                {
                    return result.InnerException is HttpRequestException or TimeoutException
                        ? Classify(result.InnerException)
                        : new LlmFailure("unreachable", null, null);
                }

                if (response.Headers.TryGetValue("Retry-After", out var header))
                {
                    retryAfter = ParseRetryAfter(header);
                }

                return ByStatus(result.Status, retryAfter);
            case TimeoutException:
            case TaskCanceledException { InnerException: TimeoutException }:
                return new LlmFailure("timeout", null, null);
            default:
                return null;
        }
    }

    private static bool IsPolicyRefusal(Exception ex) => FindPolicyRefusal(ex) is not null;

    private static Agents.LlmEndpointPolicyException? FindPolicyRefusal(Exception? ex, int depth = 0)
    {
        if (ex is null || depth > 16)
        {
            return null;
        }

        if (ex is Agents.LlmEndpointPolicyException refusal)
        {
            return refusal;
        }

        if (ex is AggregateException aggregate)
        {
            return aggregate.InnerExceptions.Select(e => FindPolicyRefusal(e, depth + 1)).FirstOrDefault(r => r is not null);
        }

        return FindPolicyRefusal(ex.InnerException, depth + 1);
    }

    private static LlmFailure? ByStatus(int status, TimeSpan? retryAfter) => status switch
    {
        429 => new LlmFailure("rate_limited", status, retryAfter),
        408 => new LlmFailure("timeout", status, retryAfter),
        >= 500 => new LlmFailure("server_error", status, retryAfter),
        _ => null
    };

    public static TimeSpan? ParseRetryAfter(string? header)
    {
        if (string.IsNullOrWhiteSpace(header))
        {
            return null;
        }

        if (double.TryParse(header, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var seconds))
        {
            return seconds >= 0 ? TimeSpan.FromSeconds(seconds) : null;
        }

        return DateTimeOffset.TryParse(header, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var date)
            ? Max(date - DateTimeOffset.UtcNow, TimeSpan.Zero)
            : null;
    }

    /// <summary>Retry-After header of a failed provider response, if any.</summary>
    public static TimeSpan? RetryAfter(HttpResponseMessage response) => response.Headers.RetryAfter switch
    {
        { Delta: { } delta } => delta,
        { Date: { } date } => Max(date - DateTimeOffset.UtcNow, TimeSpan.Zero),
        _ => null
    };

    /// <summary>
    /// Delay before attempt <paramref name="attempt"/> + 1: Retry-After when given, otherwise exponential backoff with
    /// full jitter. Null when the server asks to wait longer than the configured maximum (then the call fails).
    /// </summary>
    public static TimeSpan? RetryDelay(int attempt, LlmFailure failure, ResilienceOptions options)
    {
        if (failure.RetryAfter is { } retryAfter)
        {
            return retryAfter <= options.MaxRetryDelay ? retryAfter : null;
        }

        var exponential = options.BaseDelay.TotalMilliseconds * Math.Pow(2, attempt - 1);
        var capped = Math.Min(exponential, options.MaxRetryDelay.TotalMilliseconds);
        return TimeSpan.FromMilliseconds(capped / 2 + Random.Shared.NextDouble() * capped / 2);
    }

    public static string Describe(LlmFailure failure) => failure switch
    {
        { Reason: "unreachable" } => "is unreachable (network error)",
        { Reason: "timeout", StatusCode: null } => "did not respond in time",
        { StatusCode: 429 } => "is rate limiting requests (HTTP 429)",
        { StatusCode: { } status } => $"returned HTTP {status}",
        _ => "failed"
    };

    /// <summary>The provider's own error text for a rejected request (": reason"), or empty when it sent none.</summary>
    private static string ProviderDetail(Exception error)
    {
        string? body = null;
        if (error is ClientResultException { Status: > 0 } result)
        {
            try
            {
                body = result.GetRawResponse()?.Content?.ToString();
            }
            catch (InvalidOperationException)
            {
                // Content not buffered: no detail.
            }
        }

        return FormatProviderDetail(body);
    }

    internal const int MaxProviderDetailChars = 800;

    /// <summary>Single-line, redacted, length-limited form of a provider error body, prefixed with ": ".</summary>
    internal static string FormatProviderDetail(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return string.Empty;
        }

        var text = System.Text.RegularExpressions.Regex.Replace(Plugins.SecretRedactor.Redact(body), @"\s+", " ").Trim();
        return text.Length > MaxProviderDetailChars ? $": {text[..MaxProviderDetailChars]}…" : $": {text}";
    }

    /// <summary>User-facing message for a failure that will not be retried (any more).</summary>
    public static string FinalMessage(string endpointName, LlmFailure? failure, Exception error, int attempts, TimeSpan? refusedRetryAfter)
    {
        if (failure is not null)
        {
            var text = $"LLM endpoint '{endpointName}' {Describe(failure)}";
            if (refusedRetryAfter is { } wait)
            {
                return $"{text} and asked to retry after {Math.Ceiling(wait.TotalSeconds):0} s, which is longer than the configured maximum. Try again later.";
            }

            return attempts > 1 ? $"{text} after {attempts} attempts. Try again later." : $"{text}. Try again later.";
        }

        if (FindPolicyRefusal(error) is { } refusal)
        {
            return Plugins.SecretRedactor.Redact(refusal.Message);
        }

        var status = error switch
        {
            HttpRequestException { StatusCode: { } code } => (int?)code,
            ClientResultException { Status: > 0 } result => result.Status,
            _ => null
        };

        return status switch
        {
            401 or 403 => $"LLM endpoint '{endpointName}' returned HTTP {status}: check its API key.",
            404 => $"LLM endpoint '{endpointName}' returned HTTP 404: check its base URL and model.",
            { } code => $"LLM endpoint '{endpointName}' returned HTTP {code}{ProviderDetail(error)}.",
            _ => Plugins.SecretRedactor.Redact(error.Message)
        };
    }

    /// <summary>
    /// After a failed attempt: returns the delay before the next one (having recorded and reported the retry), or
    /// throws <see cref="LlmCallException"/> with a user-facing message when the failure is permanent, retries are not
    /// allowed, attempts are exhausted, or Retry-After exceeds the configured maximum.
    /// </summary>
    internal static async Task<TimeSpan> PrepareRetryAsync(
        Exception error,
        bool timedOut,
        bool canRetry,
        int attempt,
        string endpointName,
        LlmCallPolicy policy,
        CancellationToken ct)
    {
        var options = policy.Options;
        var failure = timedOut ? new LlmFailure("timeout", null, null) : Classify(error);
        if (failure?.Reason == "timeout")
        {
            policy.Metrics?.LlmTimeout();
        }

        var retryable = failure is not null && canRetry && attempt < options.MaxAttempts;
        var delay = retryable ? RetryDelay(attempt, failure!, options) : null;
        if (failure is null || delay is not { } wait)
        {
            var refusedRetryAfter = retryable ? failure?.RetryAfter : null;
            throw new LlmCallException(FinalMessage(endpointName, failure, error, attempt, refusedRetryAfter), error);
        }

        policy.Metrics?.LlmRetry(failure.Reason);
        policy.Logger.LogWarning(
            "LLM call to endpoint {Endpoint} failed ({Reason}, HTTP {StatusCode}); retry {NextAttempt}/{MaxAttempts} in {DelayMs} ms.",
            endpointName, failure.Reason, failure.StatusCode, attempt + 1, options.MaxAttempts, (long)wait.TotalMilliseconds);
        if (policy.OnRetry is { } onRetry)
        {
            await onRetry(
                $"LLM endpoint '{endpointName}' {Describe(failure)}; retrying in {FormatDelay(wait)} (attempt {attempt + 1} of {options.MaxAttempts})",
                ct);
        }

        return wait;
    }

    /// <summary>
    /// Non-streaming call without tools (speaker selection, memory compaction): no side effects, so every transient
    /// failure may be retried. Each attempt is bounded by the response timeout; <paramref name="ct"/> cancels backoff.
    /// </summary>
    public static async Task<ChatResponse> GetResponseWithRetryAsync(
        IChatClient client,
        IList<ChatMessage> messages,
        string endpointName,
        LlmCallPolicy policy,
        CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            policy.Metrics?.LlmAttempt();
            using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            attemptCts.CancelAfter(policy.Options.ResponseTimeout);
            Exception error;
            try
            {
                return await client.GetResponseAsync(messages, cancellationToken: attemptCts.Token);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                error = ex;
            }

            var timedOut = error is OperationCanceledException && attemptCts.IsCancellationRequested;
            var wait = await PrepareRetryAsync(error, timedOut, canRetry: true, attempt, endpointName, policy, ct);
            await Task.Delay(wait, ct);
        }
    }

    public static string FormatDelay(TimeSpan delay) =>
        delay >= TimeSpan.FromSeconds(1) ? $"{Math.Round(delay.TotalSeconds):0} s" : $"{Math.Max(0, (int)delay.TotalMilliseconds)} ms";

    private static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;
}
