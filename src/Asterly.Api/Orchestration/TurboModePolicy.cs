namespace Asterly.Api.Orchestration;

/// <summary>
/// Whether Turbo Mode may be used at all, decided from configuration so an administrator can forbid it where no
/// access-token holder can reach it (issue 584). The key is read-only at runtime: it is not stored in the database
/// and not writable through the settings API, otherwise the policy could revoke itself.
/// A room's own <see cref="Data.ChatRoom.TurboModeEnabled"/> flag stays untouched, so removing the policy restores
/// what the user had chosen before it.
/// </summary>
public static class TurboModePolicy
{
    /// <summary>The configuration key. Named in every refusal so the operator can find it without reading source.</summary>
    public const string AllowedKey = "TurboMode:Allowed";

    /// <summary>
    /// Allowed unless the configuration says otherwise: an install that never mentions the key behaves exactly as
    /// before. A value that is present but cannot be read as a bool is treated as forbidden, because an operator
    /// who typo'd the key meant to restrict Turbo Mode and must not be silently granted full access.
    /// </summary>
    public static bool IsAllowed(IConfiguration? configuration) =>
        configuration?[AllowedKey] is not string value
            || (bool.TryParse(value.Trim(), out var allowed) && allowed);

    /// <summary>What a room actually does: its own flag, clamped off when the policy forbids Turbo Mode.</summary>
    public static bool Effective(bool roomTurboModeEnabled, IConfiguration? configuration) =>
        roomTurboModeEnabled && IsAllowed(configuration);
}
