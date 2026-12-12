namespace Asterly.Api.Orchestration;

/// <summary>
/// Global per-run caps from configuration ("Limits:MaxTurnsPerRun", "Limits:MaxTokensPerRun").
/// The token budget of a run is the room value if set, else the value of the endpoint it runs on, else the global cap;
/// 0 means unlimited at every level, null means inherit. Turn limits are never unlimited.
/// The token budget is a soft guard, not an exact cap: it bounds when a run starts its next turn or stream round, so a
/// token count booked by a research helper still in flight can leave the total above it (see docs/decisions/0011, issue 492).
/// </summary>
public sealed record RunLimits(int MaxTurnsPerRun, long MaxTokensPerRun)
{
    public const int DefaultMaxTurnsPerRun = 50;
    public const long DefaultMaxTokensPerRun = 5_000_000;

    /// <summary>Rough chars-per-token ratio used when the provider reports no usage.</summary>
    private const int CharsPerToken = 4;

    public static RunLimits Read(IConfiguration? configuration) => new(
        int.TryParse(configuration?["Limits:MaxTurnsPerRun"], out var turns) && turns > 0 ? turns : DefaultMaxTurnsPerRun,
        long.TryParse(configuration?["Limits:MaxTokensPerRun"], out var tokens) && tokens >= 0 ? tokens : DefaultMaxTokensPerRun);

    public int EffectiveTurns(int roomMaxConsecutiveTurns) =>
        roomMaxConsecutiveTurns > 0 ? Math.Min(roomMaxConsecutiveTurns, MaxTurnsPerRun) : MaxTurnsPerRun;

    /// <summary>Budget in tokens (0 = unlimited): room value if set, else endpoint value if set, else the global cap.</summary>
    public long ResolveTokenBudget(int? roomMaxTokensPerRun, long? endpointMaxTokensPerRun) =>
        roomMaxTokensPerRun ?? endpointMaxTokensPerRun ?? MaxTokensPerRun;

    public static long EstimateTokens(long characters) => (characters + CharsPerToken - 1) / CharsPerToken;
}

/// <summary>
/// Accumulates the tokens of every LLM call in a run (bot turns, speaker selection, memory compaction).
/// Uses provider usage when reported; otherwise estimates from characters and marks the run as estimated.
/// </summary>
public sealed class RunTokenMeter(AsterlyMetrics? metrics = null)
{
    private readonly Dictionary<string, long> perEndpoint = new(StringComparer.Ordinal);

    // A run can hold this meter from several threads at once (a bot may call up to ResearchSubagent.MaxConcurrent
    // helpers), so every field below is written under one gate: Total and perEndpoint must move together or the run
    // budget reads a torn total, and a concurrent Dictionary write throws and takes the turn down with it.
    private readonly object gate = new();

    public long Total { get; private set; }

    /// <summary>Tokens spent on one endpoint in this run (calls added without an endpoint are not attributed).</summary>
    public long TotalFor(string endpointName)
    {
        lock (gate)
        {
            return perEndpoint.GetValueOrDefault(endpointName);
        }
    }

    public bool Estimated { get; private set; }

    /// <summary>Adds one call and returns its token count.</summary>
    public long Add(long? providerTokens, long fallbackCharacters, string? endpointName = null)
    {
        var tokens = providerTokens ?? RunLimits.EstimateTokens(fallbackCharacters);
        lock (gate)
        {
            Estimated |= providerTokens is null;
            Total += tokens;
            if (endpointName is not null)
            {
                perEndpoint[endpointName] = perEndpoint.GetValueOrDefault(endpointName) + tokens;
            }
        }
        metrics?.Tokens(tokens, estimated: providerTokens is null);
        return tokens;
    }

    /// <summary>Total tokens reported by the provider, or null when it reported none.</summary>
    public static long? ProviderTokens(Microsoft.Extensions.AI.UsageDetails? usage) =>
        usage is null || (usage.TotalTokenCount ?? usage.InputTokenCount ?? usage.OutputTokenCount) is null
            ? null
            : usage.TotalTokenCount ?? (usage.InputTokenCount ?? 0) + (usage.OutputTokenCount ?? 0);
}
