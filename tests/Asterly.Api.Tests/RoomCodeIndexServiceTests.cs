using System.Security.AccessControl;
using System.Security.Principal;
using Asterly.Api.Plugins;

namespace Asterly.Api.Tests;

public sealed class RoomCodeIndexServiceTests : IDisposable
{
    private readonly string _tempRoot;

    public RoomCodeIndexServiceTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"mafbot-index-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Fact]
    public void RefreshIndex_RespectsGitIgnoreExcludesSecretsAndReturnsSearchHits()
    {
        var roomId = Guid.NewGuid();
        var srcDir = Path.Combine(_tempRoot, "src");
        var nodeModules = Path.Combine(_tempRoot, "node_modules");
        var ignoredDir = Path.Combine(_tempRoot, "ignored_dir");
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(nodeModules);
        Directory.CreateDirectory(ignoredDir);

        File.WriteAllText(Path.Combine(_tempRoot, ".gitignore"), "ignored_dir/\n*.log\n");
        File.WriteAllText(Path.Combine(srcDir, "Program.cs"), "public class HelloWorldService\n{\n    public string Greet() => \"hello\";\n}\n");
        File.WriteAllText(Path.Combine(srcDir, "app.log"), "HelloWorldService log\n");
        File.WriteAllText(Path.Combine(_tempRoot, ".env"), "SECRET_KEY=HelloWorldService\n");
        File.WriteAllText(Path.Combine(nodeModules, "pkg.js"), "const HelloWorldService = 1;\n");
        File.WriteAllText(Path.Combine(ignoredDir, "hidden.cs"), "class HelloWorldService {}\n");

        var service = new RoomCodeIndexService();
        var status = service.RefreshIndex(roomId, [_tempRoot]);

        Assert.Equal(RoomIndexState.Ready, status.State);
        Assert.Equal(1, status.IndexedFileCount);
        Assert.Null(status.ErrorMessage);

        var hits = service.Search(roomId, "HelloWorldService");
        Assert.Single(hits);
        Assert.EndsWith("Program.cs", hits[0].FilePath);
        Assert.Equal(1, hits[0].LineNumber);
        Assert.Contains("HelloWorldService", hits[0].Excerpt);
    }

    [Fact]
    public void RefreshIndex_ReflectsFileUpdatesAndDeletions()
    {
        var roomId = Guid.NewGuid();
        var filePath = Path.Combine(_tempRoot, "Sample.cs");
        File.WriteAllText(filePath, "var initialToken = 1;\n");

        var service = new RoomCodeIndexService();
        var status1 = service.RefreshIndex(roomId, [_tempRoot]);
        Assert.Equal(1, status1.IndexedFileCount);
        Assert.Single(service.Search(roomId, "initialToken"));

        File.WriteAllText(filePath, "var updatedToken = 2;\n");
        File.SetLastWriteTimeUtc(filePath, DateTime.UtcNow.AddSeconds(5));
        var status2 = service.RefreshIndex(roomId, [_tempRoot]);
        Assert.Equal(1, status2.IndexedFileCount);
        Assert.Empty(service.Search(roomId, "initialToken"));
        Assert.Single(service.Search(roomId, "updatedToken"));

        File.Delete(filePath);
        var status3 = service.RefreshIndex(roomId, [_tempRoot]);
        Assert.Equal(0, status3.IndexedFileCount);
        Assert.Empty(service.Search(roomId, "updatedToken"));
    }

    [Fact]
    public void RefreshIndex_ReturnsErrorWhenFolderDoesNotExist()
    {
        var roomId = Guid.NewGuid();
        var missing = Path.Combine(_tempRoot, "does-not-exist");

        var service = new RoomCodeIndexService();
        var status = service.RefreshIndex(roomId, [missing]);

        Assert.Equal(RoomIndexState.Error, status.State);
        Assert.NotNull(status.ErrorMessage);
        Assert.Contains("not found", status.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RefreshIndex_SkipsAnUnreadableFolderAndSaysSo()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        File.WriteAllText(Path.Combine(_tempRoot, "Program.cs"), "class ReachableToken {}\n");
        var locked = new DirectoryInfo(Path.Combine(_tempRoot, "locked"));
        locked.Create();
        var deny = new FileSystemAccessRule(
            WindowsIdentity.GetCurrent().User!, FileSystemRights.ListDirectory, AccessControlType.Deny);
        var security = locked.GetAccessControl();
        security.AddAccessRule(deny);
        locked.SetAccessControl(security);
        try
        {
            var service = new RoomCodeIndexService();
            var roomId = Guid.NewGuid();
            var status = service.RefreshIndex(roomId, [_tempRoot]);

            Assert.Equal(RoomIndexState.Ready, status.State);
            Assert.Single(service.Search(roomId, "ReachableToken"));
            Assert.Equal("1 folder could not be read and was skipped.", status.ErrorMessage);
            Assert.Equal(status, service.GetStatus(roomId));
        }
        finally
        {
            security.RemoveAccessRule(deny);
            locked.SetAccessControl(security);
        }
    }

    [Fact]
    public void RefreshIndex_StopsAtTheSizeLimitAndSaysSo()
    {
        for (var i = 0; i < 5; i++)
        {
            File.WriteAllText(Path.Combine(_tempRoot, $"File{i}.cs"), new string('x', 100));
        }

        var service = new RoomCodeIndexService { MaxTotalBytes = 250 };
        var roomId = Guid.NewGuid();
        var status = service.RefreshIndex(roomId, [_tempRoot]);

        Assert.Equal(RoomIndexState.Ready, status.State);
        Assert.Equal(2, status.IndexedFileCount);
        Assert.StartsWith("The index reached its size limit", status.ErrorMessage);

        // A second refresh reads nothing new and must land on the same answer.
        Assert.Equal(2, service.RefreshIndex(roomId, [_tempRoot]).IndexedFileCount);
    }
}
