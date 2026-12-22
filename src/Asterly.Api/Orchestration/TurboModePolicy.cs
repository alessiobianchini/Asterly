namespace Asterly.Api.Orchestration;

/// <summary>
/// Whether Turbo Mode may be used at all, decided from configuration so an administrator can forbid it (issues 584,
/// 680). What that forbidding holds against is another account or a mistake: a leaked access token and a browser
/// session cannot lift it, and <see cref="AsterlyHost.AddUserConfigurationFile"/> pins <see cref="AllowedKey"/>
/// against the user-writable "appsettings.user.json" beside the database, so that file cannot raise it either. It is
/// not a guarantee against the Windows account Asterly runs as. The installer defaults to a per-user install
/// (<c>[Setup] PrivilegesRequired=lowest</c> in <c>installer/Asterly.iss</c>), so that same account owns the
/// "appsettings.json" in the install folder and the environment variables ASP.NET Core layers in; an elevated
/// <c>/ALLUSERS</c> install (<c>PrivilegesRequiredOverridesAllowed=commandline</c>, which lets an administrator override
/// the default from the command line) moves the install folder under <c>%ProgramFiles%</c> out of a standard user's
/// writable path, while the user-scope environment variables and "appsettings.user.json" stay writable either way. The
/// machine-policy sources that hold against the running account in both modes are
/// <c>%ProgramData%\Asterly\policy.json</c> (#898) and <c>HKLM\SOFTWARE\Policies\Asterly</c> (#584), read before the pin
/// below is captured; see "What configuration can enforce" in <c>docs/configuration.md</c>. The key is
/// read-only at runtime as well: it is not stored in the database and not writable through the settings API,
/// otherwise the policy could revoke itself.
/// A room's own <see cref="Data.ChatRoom.TurboModeEnabled"/> flag stays untouched, so removing the policy restores
/// what the user had chosen before it.
/// </summary>
public static class TurboModePolicy
{
    /// <summary>The configuration key. Named in every refusal so the operator can find it without reading source.</summary>
    public const string AllowedKey = "TurboMode:Allowed";

    /// <summary>The section the key sits under, so a scalar written in place of the object can still be read.</summary>
    internal const string SectionKey = "TurboMode";

    /// <summary>
    /// Allowed unless the configuration says otherwise: an install that never mentions the key behaves exactly as
    /// before (#584 AC3). A policy that is mentioned but cannot be read as a bool - a null value, or
    /// <c>"TurboMode"</c> written where the object belongs - is forbidden, because whoever wrote it meant to
    /// restrict Turbo Mode and must not be silently granted full access (#680 AC1).
    /// </summary>
    public static bool IsAllowed(IConfiguration? configuration)
    {
        if (configuration is null)
        {
            return true;
        }

        // The exact key first: a readable value is the only thing that decides the policy.
        if (configuration[AllowedKey] is string value)
        {
            return ReadsAsAllowed(value);
        }

        // "TurboMode": false|true is a scalar where the object belongs. Reading the boolean keeps the likeliest
        // typo working as written instead of granting full access to an install that asked to be restricted.
        if (configuration[SectionKey] is string sectionValue)
        {
            return ReadsAsAllowed(sectionValue);
        }

        return !IsMentioned(configuration);
    }

    /// <summary>What a room actually does: its own flag, clamped off when the policy forbids Turbo Mode.</summary>
    public static bool Effective(bool roomTurboModeEnabled, IConfiguration? configuration) =>
        roomTurboModeEnabled && IsAllowed(configuration);

    private static bool ReadsAsAllowed(string value) => bool.TryParse(value.Trim(), out var allowed) && allowed;

    /// <summary>
    /// True when a source stores the policy key or the section with no value at all: an empty
    /// <c>&lt;add key="TurboMode:Allowed" /&gt;</c>, or <c>"TurboMode": null</c>. <see cref="IConfigurationSection.Exists"/>
    /// cannot see those (it requires a non-empty value or children), and <c>"TurboMode"</c> is deliberately not
    /// treated as a mention when it only holds the sections every install ships, so the #584 "absent means allowed"
    /// promise holds.
    /// </summary>
    private static bool IsMentioned(IConfiguration configuration) =>
        HasValuelessEntry(configuration, AllowedKey)
        // "TurboMode" appears as a valueless section key in every install that ships the TurboMode object, so it
        // is a mention only when nothing sits under it; a real section is not a statement about the policy.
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
