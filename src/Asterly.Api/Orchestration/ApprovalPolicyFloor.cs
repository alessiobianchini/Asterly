using Asterly.Api.Data;

namespace Asterly.Api.Orchestration;

/// <summary>
/// The lowest <see cref="ApprovalPolicy"/> a bot may be set to or run with, decided from configuration so an
/// administrator can forbid an unmonitored bot (#829). The channels that hold against the local user are
/// "appsettings.json" in the install folder and the environment; <see cref="AsterlyHost.AddUserConfigurationFile"/>
/// pins <see cref="MinimumPolicyKey"/> against the user-writable "appsettings.user.json" beside the database, so
/// that file cannot lift the floor (#584 AC3's rule, applied to the second policy).
/// Unlike <see cref="TurboModePolicy"/> the floor is not the whole answer at runtime: a bot stores its own policy,
/// so the floor clamps what a write path may store (#829 AC1) and what a row already below the floor actually does
/// (#829 AC2) without touching the stored value, which is what lets removing the floor restore what the user had
/// chosen before it.
/// A floor that is mentioned but cannot be read resolves to <see cref="UnreadableFloor"/>, not to no floor: whoever
/// wrote the key meant to restrict approvals, and reading a typo as "None" would hand out exactly the latitude they
/// were trying to remove. It is still the least restrictive policy that keeps a bot usable, and the host logs the
/// applied floor at startup so the fallback is visible instead of silent.
/// </summary>
public static class ApprovalPolicyFloor
{
    /// <summary>The configuration key. Named in every refusal so the operator can find it without reading source.</summary>
    public const string MinimumPolicyKey = "Approval:MinimumPolicy";

    /// <summary>The section the key sits under, so a scalar written in place of the object can still be read.</summary>
    internal const string SectionKey = "Approval";

    /// <summary>The floor an install that never mentions the key runs with, so it behaves exactly as before (#584 AC3).</summary>
    public const ApprovalPolicy NoFloor = ApprovalPolicy.None;

    /// <summary>What a floor that is mentioned but unreadable means: the strictest policy that still lets a bot run.</summary>
    public const ApprovalPolicy UnreadableFloor = ApprovalPolicy.CriticalOnly;

    /// <summary>The floor for a decision: <see cref="NoFloor"/> when the configuration never mentions it.</summary>
    public static ApprovalPolicy Resolve(IConfiguration? configuration)
    {
        TryResolve(configuration, out var floor);
        return floor;
    }

    /// <summary>
    /// Reads the floor. Returns false when no source is supplied at all, or when the key is mentioned but cannot be
    /// read as a policy; <paramref name="floor"/> is then <see cref="UnreadableFloor"/>, so a caller that ignores the
    /// return value still gets the restrictive answer instead of failing open (#852). A configuration that mentions
    /// the key nowhere is the honest "no floor" case and returns true with <see cref="NoFloor"/>.
    /// </summary>
    public static bool TryResolve(IConfiguration? configuration, out ApprovalPolicy floor)
    {
        // #852: no source at all is not the same as a source that says nothing. Resolve is called with a nullable
        // IConfiguration from seams that obtain it from a service provider (GroupChatOrchestrator.cs) or from an
        // optional constructor parameter (RuntimeAgentFactory.cs:21), so a missing source has to read as the
        // restrictive answer, the way an unreadable value already does below. An install with genuinely no floor
        // says so by supplying a configuration that does not mention the key, which the branch after this one reads.
        if (configuration is null)
        {
            floor = UnreadableFloor;
            return false;
        }

        // The exact key first: a readable value is the only thing that decides the floor.
        if (configuration[MinimumPolicyKey] is string value)
        {
            return ReadsAsFloor(value, out floor);
        }

        // "Approval": "Always" is a scalar where the object belongs. Reading it keeps the likeliest typo working as
        // written instead of granting the latitude of no floor at all.
        if (configuration[SectionKey] is string sectionValue)
        {
            return ReadsAsFloor(sectionValue, out floor);
        }

        if (IsMentioned(configuration))
        {
            floor = UnreadableFloor;
            return false;
        }

        floor = NoFloor;
        return true;
    }

    /// <summary>What a bot actually does: its stored policy, raised to the floor. The stored row is never changed.</summary>
    public static ApprovalPolicy Effective(ApprovalPolicy stored, IConfiguration? configuration) =>
        Effective(stored, Resolve(configuration));

    /// <summary>Same as <see cref="Effective(ApprovalPolicy, IConfiguration)"/> for a caller holding a resolved floor.</summary>
    public static ApprovalPolicy Effective(ApprovalPolicy stored, ApprovalPolicy floor) =>
        stored >= floor ? stored : floor;

    /// <summary>Whether a policy a request asks for can be stored at all under the configured floor.</summary>
    public static bool IsSatisfied(ApprovalPolicy requested, IConfiguration? configuration) =>
        requested >= Resolve(configuration);

    /// <summary>The refusal body: names the key, so an operator fixes configuration instead of grepping source.</summary>
    public static string RefusalMessage(IConfiguration? configuration) =>
        $"Approval policies below {Resolve(configuration)} are disabled by policy ({MinimumPolicyKey}).";

    private static bool ReadsAsFloor(string value, out ApprovalPolicy floor)
    {
        if (TryReadPolicy(value, out floor))
        {
            return true;
        }

        floor = UnreadableFloor;
        return false;
    }

    private static bool TryReadPolicy(string value, out ApprovalPolicy policy)
    {
        // A JSON number arrives as its text ("Approval:MinimumPolicy": 2 -> "2"), and the API itself only accepts
        // policy names, so both spellings of the same value have to read the same way.
        if (Enum.TryParse(value.Trim(), ignoreCase: true, out ApprovalPolicy parsed) && Enum.IsDefined(parsed))
        {
            policy = parsed;
            return true;
        }

        policy = NoFloor;
        return false;
    }

    /// <summary>
    /// True when a source stores the policy key or the section with no value at all: an empty
    /// <c>&lt;add key="Approval:MinimumPolicy" /&gt;</c>, or <c>"Approval": null</c>. <see cref="IConfigurationSection.Exists"/>
    /// cannot see those (it requires a non-empty value or children), so a mention that says nothing is read as the
    /// restriction its author was reaching for.
    /// </summary>
    private static bool IsMentioned(IConfiguration configuration) =>
        HasValuelessEntry(configuration, MinimumPolicyKey)
        // "Approval" shows up as a valueless section key whenever the object is there, so it is a mention only when
        // nothing sits under it; an empty object says nothing about the policy.
        || (HasValuelessEntry(configuration, SectionKey) && !configuration.GetSection(SectionKey).GetChildren().Any());

    private static bool HasValuelessEntry(IConfiguration configuration, string key)
    {
        foreach (var entry in configuration.AsEnumerable())
        {
            if (entry.Value is null && entry.Key.Equals(key, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
