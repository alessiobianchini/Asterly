using System.Security;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using Asterly.Api.Plugins;
using Microsoft.Extensions.Configuration;

namespace Asterly.Api.Orchestration;

/// <summary>
/// Administrator-controlled machine policy sources: <c>HKLM\SOFTWARE\Policies\Asterly</c> and
/// <c>%ProgramData%\Asterly\policy.json</c> (#584, #898). The registry source is layered after the file, and both
/// are added before <see cref="AsterlyHost.AddUserConfigurationFile"/> reads and re-pins them, which is what makes
/// the existing deny-only ratchet hold against the user file as well.
/// Only the keys that already have both a pin and a <see cref="LockedSettings.Capture"/> branch may appear here.
/// A fourth key would be a silent fail-open: the user file overrides it, <c>Capture</c> would report nothing locked,
/// and the settings screen would honestly say "nothing is managed" while an administrator believed they had set a
/// policy. An unknown key therefore rejects that source with a visible diagnostic instead.
/// </summary>
internal static class MachinePolicy
{
    internal const string FolderName = "Asterly";
    internal const string FileName = "policy.json";
    internal const string RegistryKeyPath = @"SOFTWARE\Policies\Asterly";

    internal enum RegistryValueType
    {
        DWord,
        String,
        MultiString,
        Unsupported,
    }

    internal sealed record RegistryValue(RegistryValueType Kind, object? Value);

    internal enum RegistryStatus
    {
        UnsupportedPlatform,
        Absent,
        Applied,
        RejectedUnknownSettings,
        Malformed,
        Unreadable,
    }

    internal sealed record RegistryOutcome(
        RegistryStatus Result,
        IReadOnlyList<string>? UnknownSettings = null,
        IReadOnlyList<string>? InvalidSettings = null,
        string? McpCommandsSnapshot = null);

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

    internal sealed record Outcome(
        Status Result,
        string Path,
        IReadOnlyList<string>? UnknownSettings = null,
        string? McpCommandsSnapshot = null)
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
            return new(Status.Malformed, filePath, McpCommandsSnapshot: "[]");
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

    internal static RegistryOutcome ApplyRegistry(
        ConfigurationManager configuration,
        IReadOnlyDictionary<string, RegistryValue>? values = null)
    {
        if (values is null)
        {
            if (!OperatingSystem.IsWindows())
            {
                return new(RegistryStatus.UnsupportedPlatform);
            }

            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(RegistryKeyPath, writable: false);
                if (key is null)
                {
                    return new(RegistryStatus.Absent);
                }

                var valueNames = key.GetValueNames();
                var unknownValues = valueNames
                    .Where(name => !AllowedKeys.Contains(name, StringComparer.OrdinalIgnoreCase))
                    .ToArray();
                if (unknownValues.Length > 0)
                {
                    FailClosed(configuration);
                    return new(RegistryStatus.RejectedUnknownSettings, unknownValues, McpCommandsSnapshot: "[]");
                }

                var registryValues = new Dictionary<string, RegistryValue>(StringComparer.OrdinalIgnoreCase);
                foreach (var name in valueNames)
                {
                    var kind = key.GetValueKind(name) switch
                    {
                        RegistryValueKind.DWord => RegistryValueType.DWord,
                        RegistryValueKind.String => RegistryValueType.String,
                        RegistryValueKind.MultiString => RegistryValueType.MultiString,
                        _ => RegistryValueType.Unsupported,
                    };
                    registryValues[name] = new(
                        kind,
                        key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames));
                }

                values = registryValues;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
            {
                FailClosed(configuration);
                return new(RegistryStatus.Unreadable, McpCommandsSnapshot: "[]");
            }
        }

        if (values.Count == 0)
        {
            return new(RegistryStatus.Absent);
        }

        var unknown = values.Keys
            .Where(name => !AllowedKeys.Contains(name, StringComparer.OrdinalIgnoreCase))
            .ToArray();
        if (unknown.Length > 0)
        {
            FailClosed(configuration);
            return new(RegistryStatus.RejectedUnknownSettings, unknown, McpCommandsSnapshot: "[]");
        }

        var settings = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var invalid = new List<string>();
        string? mcpCommandsSnapshot = null;
        foreach (var (name, value) in values)
        {
            var canonicalName = AllowedKeys.First(
                allowed => allowed.Equals(name, StringComparison.OrdinalIgnoreCase));
            switch (canonicalName)
            {
                case TurboModePolicy.AllowedKey:
                    if (value.Kind is RegistryValueType.DWord && value.Value is int allowed && allowed is 0 or 1)
                    {
                        settings[name] = allowed == 1 ? "true" : "false";
                    }
                    else
                    {
                        invalid.Add(name);
                    }

                    break;

                case ApprovalPolicyFloor.MinimumPolicyKey:
                    if (value.Kind is RegistryValueType.String && value.Value is string minimumPolicy)
                    {
                        settings[name] = minimumPolicy;
                    }
                    else
                    {
                        invalid.Add(name);
                    }

                    break;

                case McpCommandPolicy.AllowedCommandsKey:
                    if (value.Kind is RegistryValueType.MultiString && value.Value is string[] commands &&
                        !commands.Any(string.IsNullOrWhiteSpace))
                    {
                        for (var index = 0; index < commands.Length; index++)
                        {
                            settings[$"{name}:{index}"] = commands[index];
                        }

                        settings[name] = null;
                        mcpCommandsSnapshot = JsonSerializer.Serialize(commands);
                    }
                    else
                    {
                        invalid.Add(name);
                    }

                    break;
            }
        }

        if (invalid.Count > 0)
        {
            FailClosed(configuration);
            return new(RegistryStatus.Malformed, InvalidSettings: invalid, McpCommandsSnapshot: "[]");
        }

        configuration.AddInMemoryCollection(settings);
        if (mcpCommandsSnapshot is not null)
        {
            configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                [McpCommandPolicy.SnapshotKey] = mcpCommandsSnapshot,
            });
        }

        return new(RegistryStatus.Applied, McpCommandsSnapshot: mcpCommandsSnapshot);
    }

    /// <summary>
    /// Marks all three supported settings as restricted, and clears the internal MCP snapshot so an earlier allowlist
    /// cannot survive an invalid policy source through configuration-array merging.
    /// </summary>
    private static void FailClosed(ConfigurationManager configuration) =>
        configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            [TurboModePolicy.AllowedKey] = null,
            [ApprovalPolicyFloor.MinimumPolicyKey] = null,
            [McpCommandPolicy.AllowedCommandsKey] = null,
            [McpCommandPolicy.SnapshotKey] = "[]",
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
