namespace MAFBot.Api.Orchestration;

/// <summary>
/// Global per-run caps from configuration ("Limits:MaxTurnsPerRun", "Limits:MaxTokensPerRun").
/// A room can only lower a cap, never raise it; a room value of 0/null means "use the global cap".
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

    public long EffectiveTokens(int? roomMaxTokensPerRun) =>
        MaxTokensPerRun <= 0
            ? (roomMaxTokensPerRun is > 0 ? roomMaxTokensPerRun.Value : 0)
            : (roomMaxTokensPerRun is > 0 ? Math.Min(roomMaxTokensPerRun.Value, MaxTokensPerRun) : MaxTokensPerRun);

    public static long EstimateTokens(long characters) => (characters + CharsPerToken - 1) / CharsPerToken;
}

/// <summary>
/// Accumulates the tokens of every LLM call in a run (bot turns, speaker selection, memory compaction).
/// Uses provider usage when reported; otherwise estimates from characters and marks the run as estimated.
/// </summary>
public sealed class RunTokenMeter(MafBotMetrics? metrics = null)
{
    public long Total { get; private set; }

    public bool Estimated { get; private set; }

    /// <summary>Adds one call and returns its token count.</summary>
    public long Add(long? providerTokens, long fallbackCharacters)
    {
        var tokens = providerTokens ?? RunLimits.EstimateTokens(fallbackCharacters);
        Estimated |= providerTokens is null;
        Total += tokens;
        metrics?.Tokens(tokens, estimated: providerTokens is null);
        return tokens;
    }

    /// <summary>Total tokens reported by the provider, or null when it reported none.</summary>
    public static long? ProviderTokens(Microsoft.Extensions.AI.UsageDetails? usage) =>
        usage is null || (usage.TotalTokenCount ?? usage.InputTokenCount ?? usage.OutputTokenCount) is null
            ? null
            : usage.TotalTokenCount ?? (usage.InputTokenCount ?? 0) + (usage.OutputTokenCount ?? 0);
}
