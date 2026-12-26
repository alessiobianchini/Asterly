using System.Security;
using System.Text.Json;
using Microsoft.Win32;
using Asterly.Api.Plugins;
using Microsoft.Extensions.Configuration;

namespace Asterly.Api.Orchestration;

/// <summary>
/// Administrator-controlled machine policy source: <c>HKLM\SOFTWARE\Policies\Asterly</c> (#584). It is added before
/// <see cref="AsterlyHost.AddUserConfigurationFile"/> reads and re-pins it, which is what makes the existing deny-only
/// ratchet hold against the user file as well.
/// Only the keys that already have both a pin and a <see cref="LockedSettings.Capture"/> branch may appear here.
/// A fourth key would be a silent fail-open: the user file overrides it, <c>Capture</c> would report nothing locked,
/// and the settings screen would honestly say "nothing is managed" while an administrator believed they had set a
/// policy. An unknown key therefore rejects that source with a visible diagnostic instead.
/// </summary>
internal static class MachinePolicy
{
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

    private static readonly string[] AllowedKeys =
    [
        TurboModePolicy.AllowedKey,
        ApprovalPolicyFloor.MinimumPolicyKey,
        McpCommandPolicy.AllowedCommandsKey,
    ];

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
                        // Trimmed once here, so the pinned snapshot and the configuration array say the same thing the
                        // file reader would (McpCommandPolicy.ReadConfiguredList trims each entry). IsAllowed compares
                        // a command's first token against this list without trimming it, so a padded registry entry
                        // would refuse a command the settings UI honestly advertises as allowed (#930).
                        var trimmedCommands = commands.Select(command => command.Trim()).ToArray();
                        for (var index = 0; index < trimmedCommands.Length; index++)
                        {
                            settings[$"{name}:{index}"] = trimmedCommands[index];
                        }

                        settings[name] = null;
                        mcpCommandsSnapshot = JsonSerializer.Serialize(trimmedCommands);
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

}
