using Asterly.Api.Plugins;

namespace Asterly.Api.Tests;

/// <summary>#270: "cannot verify the link" and "the link leads outside" are different failures with different wording.</summary>
public sealed class LinkDiagnosisTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "mafbot-270-room");
    private static readonly string[] Roots = [Root];

    [Fact]
    public void AnUnreadableLink_IsReportedAsUnresolvable_NotAsOutside()
    {
        var path = Path.Combine(Root, "alias", "note.txt");

        var result = TerminalCommandClassifier.CheckLinks(path, Roots, _ => throw new IOException("blocked"));

        Assert.Equal(LinkCheck.Unresolvable, result);
    }

    [Fact]
    public void ALinkWhoseTargetIsOutside_IsReportedAsOutside()
    {
        var path = Path.Combine(Root, "alias", "note.txt");
        var outside = Path.Combine(Path.GetTempPath(), "somewhere-else");

        var result = TerminalCommandClassifier.CheckLinks(path, Roots, current => current.EndsWith("alias", StringComparison.Ordinal) ? outside : null);

        Assert.Equal(LinkCheck.Outside, result);
    }

    [Fact]
    public void ALinkWhoseTargetIsInside_AndPlainPaths_AreInside()
    {
        var path = Path.Combine(Root, "alias", "note.txt");
        var inside = Path.Combine(Root, "real");

        Assert.Equal(LinkCheck.Inside, TerminalCommandClassifier.CheckLinks(path, Roots, current => current.EndsWith("alias", StringComparison.Ordinal) ? inside : null));
        Assert.Equal(LinkCheck.Inside, TerminalCommandClassifier.CheckLinks(path, Roots, _ => null));
    }

    [Fact]
    public void TheUnresolvableMessage_DoesNotClaimTheFileIsOutsideAndDoesNotEchoATarget()
    {
        var message = RoomFilesystemTools.AccessDeniedMessage("alias/note.txt", LinkCheck.Unresolvable);

        Assert.Contains("cannot resolve the link target", message);
        Assert.DoesNotContain("outside", message);
        Assert.Contains("alias/note.txt", message);
        Assert.Contains("outside the room's allowed folders", RoomFilesystemTools.AccessDeniedMessage("x", LinkCheck.Outside));
    }
}
