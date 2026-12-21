using System.Text.RegularExpressions;
using Asterly.Api.Data;

namespace Asterly.Api.Tests;

/// <summary>
/// F2 of the #830 security review: the settings UI mirrors the server-side approval clamp with a client-side
/// ordering (<c>APPROVAL_POLICY_ORDER</c> in settingsLocks.ts:29) that decides which dropdown options render as
/// "not allowed by your organization". That array is hand-written and duplicated from this enum, so reordering or
/// renaming ApprovalPolicy here would silently grey out the wrong option - a weaker choice advertised as refused,
/// or a refused one left selectable in the UI until the save endpoint rejects it (BotsEndpoints.cs:39).
/// No test covered that coupling before #890; this pins it against the single source of truth.
/// </summary>
public class ApprovalPolicyOrderDriftTests
{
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

    [Fact]
    public void ClientApprovalPolicyOrder_MatchesBackendEnumOrder()
    {
        var path = RepoFile("src", "asterly-web", "src", "components", "settings", "settingsLocks.ts");
        Assert.True(File.Exists(path), $"{path} no longer exists; update this drift guard with it.");

        var source = File.ReadAllText(path);
        var declaration = Regex.Match(source, @"APPROVAL_POLICY_ORDER:\s*ApprovalPolicy\[\]\s*=\s*\[(?<members>[^\]]*)\]");
        Assert.True(declaration.Success, $"{path} no longer declares APPROVAL_POLICY_ORDER in the parsed form.");

        var clientOrder = declaration.Groups["members"].Value
            .Split(',')
            .Select(entry => entry.Trim().Trim('\'', '"'))
            .Where(entry => entry.Length > 0)
            .ToArray();

        // Enum.GetNames returns members in declaration order, which is exactly the weakest -> strongest order
        // isBelowApprovalFloor compares indexes on.
        var backendOrder = Enum.GetNames<ApprovalPolicy>();

        Assert.Equal(backendOrder, clientOrder);
    }
}
