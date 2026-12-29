using System.Diagnostics;
using Asterly.Api.Plugins;
using Microsoft.Extensions.AI;

namespace Asterly.Api.Tests;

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

    internal static bool TryCreateDirectoryLink(string link, string target)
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

    [Theory]
    [InlineData("escape")]
    [InlineData("loop")]
    public void CodeIndex_DoesNotFollowALinkOutsideTheRoomOrALoop(string kind)
    {
        File.WriteAllText(Path.Combine(_outside, "Leak.cs"), "class OutsideToken {}\n");
        File.WriteAllText(Path.Combine(_root, "Inside.cs"), "class InsideToken {}\n");
        if (!TryCreateDirectoryLink(Path.Combine(_root, kind), kind == "loop" ? _root : _outside))
        {
            return;
        }

        var service = new RoomCodeIndexService();
        var roomId = Guid.NewGuid();
        var status = service.RefreshIndex(roomId, [_root]);

        Assert.Empty(service.Search(roomId, "OutsideToken"));
        Assert.Equal(RoomIndexState.Ready, status.State);
        Assert.Single(service.Search(roomId, "InsideToken"));
        Assert.Equal(1, status.IndexedFileCount);
    }
}
