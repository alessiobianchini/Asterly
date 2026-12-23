using System.Text.RegularExpressions;
using Asterly.Api.Orchestration;
using Asterly.Api.Plugins;

namespace Asterly.Api.Tests;

/// <summary>
/// The settings UI decides what renders as "Managed by your organization" by comparing configuration key strings it
/// hand-copies (<c>settingsLocks.ts:9-11</c>) against what the backend reports as locked
/// (<c>LockedSettings.Capture</c>, LockedSettings.cs:43-54). Nothing derives those strings from the server, so a key
/// renamed on either side reads as "not locked" in the UI and the control becomes editable again - the fail-open
/// direction #830 exists to prevent, and it fails silently because the save endpoint still refuses (#829 AC1).
/// <see cref="ApprovalPolicyOrderDriftTests"/> already proves that guarding a cross-language copy is cheap and
/// accepted here; it pins only the policy array, not the three keys. This pins those keys and the copy table that
/// explains them, in both directions.
/// </summary>
public class ManagedSettingsKeyDriftTests
{
    /// <summary>The single source of truth on the backend: every key <see cref="LockedSettings.Capture"/> can report.</summary>
    private static readonly string[] BackendLockedKeys =
    [
        ApprovalPolicyFloor.MinimumPolicyKey,
        TurboModePolicy.AllowedKey,
        McpCommandPolicy.AllowedCommandsKey,
    ];

    /// <summary>Walks up from the test binaries to the folder holding Asterly.sln, so a stray file cannot pin a foreign tree.</summary>
    private static string RepoFile(params string[] parts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Asterly.sln")))
        {
            dir = dir.Parent;
        }

        return Path.Combine([dir?.FullName ?? throw new FileNotFoundException("Asterly.sln was not found above the test binaries."), .. parts]);
    }

    private static string LocksSource()
    {
        var path = RepoFile("src", "asterly-web", "src", "components", "settings", "settingsLocks.ts");
        Assert.True(File.Exists(path), $"{path} no longer exists; update this drift guard with it.");
        return File.ReadAllText(path);
    }

    /// <summary>
    /// Every exported <c>*_KEY</c> string constant, as name -> value. Matching on the suffix rather than on three
    /// literal names keeps the guard honest: adding a fourth lock to either side lands in these assertions instead of
    /// needing a second edit here, which is the failure mode a hand-written list would itself have.
    /// </summary>
    private static Dictionary<string, string> ClientKeyConstants(string source) =>
        Regex.Matches(source, @"export const (?<name>[A-Z0-9_]*KEY)[^=]*=\s*'(?<value>[^']*)'")
            .ToDictionary(match => match.Groups["name"].Value, match => match.Groups["value"].Value, StringComparer.Ordinal);

    /// <summary>
    /// The client's copy of the wire contract must equal the backend's, as a set. A rename on either side, a key added
    /// to one side only, or a stale key the backend stopped reporting all fail here.
    /// </summary>
    [Fact]
    public void ClientLockedSettingKeys_MatchWhatBackendCanReport()
    {
        var clientKeys = ClientKeyConstants(LocksSource()).Values.ToArray();

        Assert.True(clientKeys.Length > 0, "settingsLocks.ts no longer declares any *KEY constant in the parsed form.");
        Assert.Equal(BackendLockedKeys.OrderBy(key => key, StringComparer.Ordinal), clientKeys.OrderBy(key => key, StringComparer.Ordinal));
    }

    /// <summary>
    /// An unknown locked key still renders as managed with the raw key as its label (<c>describeLockedSetting</c>,
    /// settingsLocks.ts:74-78), which is honest but unreadable to an operator. Every key the backend can report must
    /// therefore have an entry in the copy table, so a new policy ships with a sentence explaining it.
    /// </summary>
    [Fact]
    public void EveryLockedSettingKey_HasUserFacingCopy()
    {
        var source = LocksSource();
        var constants = ClientKeyConstants(source);
        var table = Regex.Match(source, @"LOCKED_SETTING_COPY[^=]*=\s*\{(?<body>.*)\n\}", RegexOptions.Singleline);
        Assert.True(table.Success, "settingsLocks.ts no longer declares LOCKED_SETTING_COPY in the parsed form.");

        // The table is keyed by lowercased constant reference (settingsLocks.ts:50-67), so resolve names to values.
        var copiedKeys = Regex.Matches(table.Groups["body"].Value, @"\[(?<name>[A-Z0-9_]*KEY)\.toLowerCase\(\)\]")
            .Select(match => constants.TryGetValue(match.Groups["name"].Value, out var value)
                ? value
                : throw new InvalidOperationException($"LOCKED_SETTING_COPY references {match.Groups["name"].Value}, which is not an exported *KEY constant."))
            .ToArray();

        Assert.Equal(BackendLockedKeys.OrderBy(key => key, StringComparer.Ordinal), copiedKeys.OrderBy(key => key, StringComparer.Ordinal));
    }
}
