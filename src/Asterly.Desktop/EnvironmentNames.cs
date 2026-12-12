using System.Collections.Concurrent;

namespace Asterly.Desktop;

/// <summary>
/// Reads an environment variable by its Asterly name first and falls back to the pre-rename MAFBOT_ name (issue 433),
/// saying once per name that the old one is deprecated. The value is never logged.
/// </summary>
internal static class EnvironmentNames
{
    private static readonly ConcurrentDictionary<string, bool> Reported = new(StringComparer.Ordinal);

    public static string? Read(string name, string legacyName, Action<string>? log = null)
    {
        var value = Environment.GetEnvironmentVariable(name);
        if (!string.IsNullOrEmpty(value))
        {
            return value;
        }

        value = Environment.GetEnvironmentVariable(legacyName);
        if (!string.IsNullOrEmpty(value) && Reported.TryAdd(legacyName, true))
        {
            log?.Invoke($"The environment variable {legacyName} is deprecated; use {name}. The old name still works for now.");
        }

        return string.IsNullOrEmpty(value) ? null : value;
    }

    internal static void ResetDeprecationNotices() => Reported.Clear();
}
