using System.Text;
using System.Text.Json;
using Asterly.Api.Plugins;
using Microsoft.Extensions.Configuration;

namespace Asterly.Api.Orchestration;

/// <summary>
/// The one configuration source a standard user cannot write: <c>%ProgramData%\Asterly\policy.json</c>, created by an
/// elevated administrator (#898). Until now every policy key was read from the install folder, the environment and
/// <c>appsettings.user.json</c>, all of which the account Asterly runs as owns on a per-user install, so
/// <see cref="TurboModePolicy"/>, <see cref="ApprovalPolicyFloor"/> and <see cref="McpCommandPolicy"/> could restrict
/// another account or a mistake but not that account. This file is layered in after those sources and before
/// <see cref="AsterlyHost.AddUserConfigurationFile"/> reads and re-pins them, which is what makes the existing
/// deny-only ratchet hold against the user file as well.
/// Only the keys that already have both a pin and a <see cref="LockedSettings.Capture"/> branch may appear here.
/// A fourth key would be a silent fail-open: the user file overrides it, <c>Capture</c> would report nothing locked,
/// and the settings screen would honestly say "nothing is managed" while an administrator believed they had set a
/// policy. An unknown key therefore rejects the whole file with a visible diagnostic instead.
/// </summary>
internal static class MachinePolicy
{
    internal const string FolderName = "Asterly";
    internal const string FileName = "policy.json";

    /// <summary>The section roots a policy file may use as a scalar, e.g. <c>"TurboMode": false</c>.</summary>
    private static readonly string[] AllowedSectionScalars = [TurboModePolicy.SectionKey, ApprovalPolicyFloor.SectionKey];

    private static readonly string[] AllowedKeys =
    [
        TurboModePolicy.AllowedKey,
        ApprovalPolicyFloor.MinimumPolicyKey,
        McpCommandPolicy.AllowedCommandsKey,
    ];

    internal enum Status
    {
        /// <summary>No file at that path, or one that could not be opened: today's behaviour, unchanged.</summary>
        Absent,

        /// <summary>The file was added as a configuration source.</summary>
        Applied,

        /// <summary>The file named something that is not policy; none of it was applied.</summary>
        RejectedUnknownSettings,

        /// <summary>The file could not be read as JSON; what it can restrict now fails closed.</summary>
        Malformed,
    }

    internal sealed record Outcome(Status Result, string Path, IReadOnlyList<string>? UnknownSettings = null)
    {
        public readonly bool Failed = Result is Status.RejectedUnknownSettings or Status.Malformed;
    }

    /// <summary>
    /// Never read from configuration or the environment: an account that could set this path could author the
    /// highest-precedence source in it and raise a verdict the install folder had forbidden (#680). Tests pass the
    /// path as an argument to <see cref="Apply(ConfigurationManager, string)"/> for the same reason - they cannot
    /// write to the real <c>%ProgramData%</c>, and nothing else can either.
    /// </summary>
    public static string DefaultFilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), FolderName, FileName);

    /// <summary>
    /// Layers the policy file in if it is there. Returns what happened so startup can log it: an administrator whose
    /// file was ignored has to find out without reading source.
    /// </summary>
    public static Outcome Apply(ConfigurationManager configuration) => Apply(configuration, DefaultFilePath);

    public static Outcome Apply(ConfigurationManager configuration, string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return new(Status.Absent, filePath);
        }

        List<string> settings;
        try
        {
            settings = ReadSettingNames(filePath);
        }
        catch (JsonException)
        {
            // AC2: a malformed file fails closed rather than being skipped, because whoever wrote it meant to
            // restrict these settings and a stray comma must not hand back the latitude they removed.
            FailClosed(configuration);
            return new(Status.Malformed, filePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new(Status.Absent, filePath);
        }

        var unknown = settings.Where(name => !IsPolicySetting(name)).ToArray();
        if (unknown.Length > 0)
        {
            return new(Status.RejectedUnknownSettings, filePath, unknown);
        }

        configuration.AddJsonFile(filePath, optional: false, reloadOnChange: false);
        return new(Status.Applied, filePath);
    }

    /// <summary>
    /// The valueless form of every setting this file is allowed to restrict. Each policy already reads a mention with
    /// no readable value as its restrictive answer, so nothing here duplicates a rule: the keys are mentioned and the
    /// policies fail closed on their own.
    /// </summary>
    private static void FailClosed(ConfigurationManager configuration) =>
        configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            [TurboModePolicy.AllowedKey] = null,
            [ApprovalPolicyFloor.MinimumPolicyKey] = null,
            [McpCommandPolicy.AllowedCommandsKey] = null,
        });

    private static bool IsPolicySetting(string name) =>
        AllowedKeys.Any(allowed => string.Equals(allowed, name, StringComparison.OrdinalIgnoreCase))
        || AllowedSectionScalars.Any(section => string.Equals(section, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>The leaf setting names the file mentions, flattened the way the configuration provider flattens them.</summary>
    private static List<string> ReadSettingNames(string filePath)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(filePath, Encoding.UTF8));
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("The policy file must contain a JSON object.");
        }

        var names = new List<string>();
        Collect(document.RootElement, prefix: null, names);
        return names;

        static void Collect(JsonElement element, string? prefix, List<string> names)
        {
            if (element.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in element.EnumerateObject())
                {
                    var name = prefix is null ? property.Name : prefix + ":" + property.Name;
                    if (property.Value.ValueKind == JsonValueKind.Object)
                    {
                        Collect(property.Value, name, names);
                    }
                    else
                    {
                        names.Add(name);
                    }
                }
            }
            else if (prefix is not null)
            {
                names.Add(prefix);
            }
        }
    }
}
