using System.Diagnostics;
using MAFBot.Api.Plugins;
using Microsoft.Extensions.AI;

namespace MAFBot.Api.Tests;

/// <summary>#106: a symlink or junction inside an allowed folder must not lead outside it.</summary>
public sealed class RoomFilesystemLinkTests : IDisposable
{
    private readonly string _base = Path.Combine(Path.GetTempPath(), $"mafbot-link-test-{Guid.NewGuid():N}");
    private readonly string _root;
    private readonly string _outside;

    public RoomFilesystemLinkTests()
    {
        _root = Path.Combine(_base, "room");
        _outside = Path.Combine(_base, "outside");
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(_outside);
        File.WriteAllText(Path.Combine(_outside, "secret.txt"), "TOP-SECRET");
    }

    public void Dispose()
    {
        // Remove links first so the recursive delete never walks into the targets.
        foreach (var dir in Directory.Exists(_root) ? Directory.EnumerateDirectories(_root) : [])
        {
            if (new DirectoryInfo(dir).LinkTarget is not null)
            {
                Directory.Delete(dir);
            }
        }

        if (Directory.Exists(_base))
        {
            Directory.Delete(_base, recursive: true);
        }
    }

    private static bool TryCreateDirectoryLink(string link, string target)
    {
        try
        {
            Directory.CreateSymbolicLink(link, target);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!OperatingSystem.IsWindows())
            {
                return false;
            }
        }

        using var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
        {
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        });
        process!.WaitForExit();
        return process.ExitCode == 0 && Directory.Exists(link);
    }

    private async Task<string> InvokeAsync(string tool, Dictionary<string, object?> args)
    {
        var tools = RoomFilesystemTools.CreateTools([_root]);
        var function = Assert.IsAssignableFrom<AIFunction>(tools.Single(t => t.Name == tool));
        return (await function.InvokeAsync(new AIFunctionArguments(args)))?.ToString() ?? string.Empty;
    }

    [Fact]
    public async Task ReadFile_ThroughLinkOutsideRoot_IsDenied()
    {
        if (!TryCreateDirectoryLink(Path.Combine(_root, "ref"), _outside)) { return; }

        var result = await InvokeAsync("room_read_file", new() { ["path"] = Path.Combine(_root, "ref", "secret.txt") });

        Assert.DoesNotContain("TOP-SECRET", result);
        Assert.Contains("Access denied", result);
    }

    [Fact]
    public async Task ListDirectory_ThroughLinkOutsideRoot_IsDenied()
    {
        if (!TryCreateDirectoryLink(Path.Combine(_root, "ref"), _outside)) { return; }

        var result = await InvokeAsync("room_list_directory", new() { ["path"] = Path.Combine(_root, "ref") });

        Assert.DoesNotContain("secret.txt", result);
        Assert.Contains("Access denied", result);
    }

    [Fact]
    public async Task WriteFile_ThroughLinkOutsideRoot_IsDeniedAndWritesNothing()
    {
        if (!TryCreateDirectoryLink(Path.Combine(_root, "ref"), _outside)) { return; }

        var result = await InvokeAsync("room_write_file", new() { ["path"] = Path.Combine(_root, "ref", "pwned.txt"), ["content"] = "x" });

        Assert.Contains("Access denied", result);
        Assert.False(File.Exists(Path.Combine(_outside, "pwned.txt")));
    }

    [Fact]
    public async Task EditFile_ThroughLinkOutsideRoot_IsDeniedAndLeavesFileUntouched()
    {
        if (!TryCreateDirectoryLink(Path.Combine(_root, "ref"), _outside)) { return; }

        var result = await InvokeAsync("room_edit_file", new()
        {
            ["path"] = Path.Combine(_root, "ref", "secret.txt"),
            ["target"] = "TOP-SECRET",
            ["replacement"] = "CHANGED"
        });

        Assert.Contains("Access denied", result);
        Assert.Equal("TOP-SECRET", File.ReadAllText(Path.Combine(_outside, "secret.txt")));
    }

    [Fact]
    public async Task SearchFiles_DoesNotListFilesBehindALinkOutsideRoot()
    {
        if (!TryCreateDirectoryLink(Path.Combine(_root, "ref"), _outside)) { return; }
        File.WriteAllText(Path.Combine(_root, "inside.txt"), "ok");

        var result = await InvokeAsync("room_search_files", new() { ["pattern"] = "*.txt" });

        Assert.Contains("inside.txt", result);
        Assert.DoesNotContain("secret.txt", result);
    }

    // The only case here that needs the OS to actually traverse the link. Where it cannot, our guard reads the
    // link target, gets an IOException and fails closed (#270), so the read is denied and this test would be red
    // for a reason unrelated to #106. Skipping it is loud; silently passing a traversal we never performed is not.
    [JunctionCapableFact]
    public async Task ReadFile_ThroughLinkInsideRoot_KeepsWorking()
    {
        var realDir = Path.Combine(_root, "real");
        Directory.CreateDirectory(realDir);
        File.WriteAllText(Path.Combine(realDir, "note.txt"), "inside-content");
        if (!TryCreateDirectoryLink(Path.Combine(_root, "alias"), realDir)) { return; }

        var result = await InvokeAsync("room_read_file", new() { ["path"] = Path.Combine(_root, "alias", "note.txt") });

        Assert.Contains("inside-content", result);
    }

    // #270: the two denials used to share one state, so an unreadable link target was reported as an escape.
    // The probe seam makes each branch reachable without depending on what this sandbox allows.
    [Fact]
    public void CheckLinks_UnreadableLinkTarget_IsUnresolvableNotOutside()
    {
        var link = Path.Combine(_root, "alias", "note.txt");

        Assert.Equal(TerminalCommandClassifier.LinkState.Unresolvable,
            TerminalCommandClassifier.CheckLinks(link, [_root], _ => throw new IOException("Access denied")));
    }

    [Fact]
    public void CheckLinks_LinkResolvingToNothing_IsUnresolvableNotOutside()
    {
        var link = Path.Combine(_root, "alias", "note.txt");

        Assert.Equal(TerminalCommandClassifier.LinkState.Unresolvable,
            TerminalCommandClassifier.CheckLinks(link, [_root], current => current.EndsWith("alias") ? (true, null) : (false, null)));
    }

    [Fact]
    public void CheckLinks_LinkTargetOutsideRoots_IsOutside()
    {
        var link = Path.Combine(_root, "alias", "note.txt");

        Assert.Equal(TerminalCommandClassifier.LinkState.Outside,
            TerminalCommandClassifier.CheckLinks(link, [_root],
                current => current.EndsWith("alias") ? (true, Path.Combine(_outside, "secret.txt")) : (false, null)));
    }

    [Fact]
    public void CheckLinks_LinkTargetInsideRoots_IsClear()
    {
        var link = Path.Combine(_root, "alias", "note.txt");

        Assert.Equal(TerminalCommandClassifier.LinkState.Clear,
            TerminalCommandClassifier.CheckLinks(link, [_root],
                current => current.EndsWith("alias") ? (true, Path.Combine(_root, "real")) : (false, null)));
        Assert.False(TerminalCommandClassifier.ThroughLinkOutside(link, [_root]));
    }

    [Fact]
    public async Task ReadFile_BrokenLinkInsideRoot_NeverClaimsItEscapedTheAllowedFolders()
    {
        var gone = Path.Combine(_base, "gone");
        Directory.CreateDirectory(gone);
        if (!TryCreateDirectoryLink(Path.Combine(_root, "alias"), gone)) { return; }
        Directory.Delete(gone);

        string result;
        try
        {
            result = await InvokeAsync("room_read_file", new() { ["path"] = Path.Combine(_root, "alias", "note.txt") });
        }
        finally
        {
            // Recreate the target so the link is resolvable again and Dispose can remove it by its LinkTarget.
            Directory.CreateDirectory(gone);
        }

        Assert.DoesNotContain("outside the room's allowed folders", result);
    }
}
