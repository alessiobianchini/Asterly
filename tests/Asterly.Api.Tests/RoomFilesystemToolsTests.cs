using Asterly.Api.Plugins;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Asterly.Api.Tests;

public sealed class RoomFilesystemToolsTests : IDisposable
{
    private readonly string _tempRoot;

    public RoomFilesystemToolsTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"mafbot-fs-test-{Guid.NewGuid():N}");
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
    public async Task SearchFiles_SupportsDoubleStarGlobAndExcludesNodeModules()
    {
        var uiDir = Path.Combine(_tempRoot, "src", "components", "ui", "SlideOver");
        var nodeModules = Path.Combine(_tempRoot, "node_modules", "pkg");
        Directory.CreateDirectory(uiDir);
        Directory.CreateDirectory(nodeModules);

        File.WriteAllText(Path.Combine(uiDir, "SlideOver.tsx"), "export function SlideOver() {}");
        File.WriteAllText(Path.Combine(nodeModules, "SlideOver.js"), "ignored");

        var tools = RoomFilesystemTools.CreateTools([_tempRoot]);
        var searchTool = Assert.IsAssignableFrom<AIFunction>(tools.Single(t => t.Name == "room_search_files"));

        var result = (await searchTool.InvokeAsync(new AIFunctionArguments
        {
            ["pattern"] = "**/SlideOver*"
        }))?.ToString();

        Assert.NotNull(result);
        Assert.Contains("SlideOver.tsx", result);
        Assert.DoesNotContain("node_modules", result);
    }

    [Fact]
    public void RollingFileLoggerProvider_WritesWarningsAndErrorsOnly()
    {
        var logPath = Path.Combine(_tempRoot, "logs", "api.log");
        using var provider = new RollingFileLoggerProvider(logPath, LogLevel.Warning);
        var logger = provider.CreateLogger("Asterly.Api.Test");

        logger.LogInformation("ignored info");
        logger.LogWarning("warn message");
        logger.LogError(new InvalidOperationException("boom"), "error message");

        var content = File.ReadAllText(logPath);
        Assert.DoesNotContain("ignored info", content);
        Assert.Contains("[Warning] Asterly.Api.Test: warn message", content);
        Assert.Contains("[Error] Asterly.Api.Test: error message", content);
        Assert.Contains("InvalidOperationException: boom", content);
    }

    [Fact]
    public async Task WriteAndEditFile_WorkInsideAllowedFolderAndBlockEscape()
    {
        var tools = RoomFilesystemTools.CreateTools([_tempRoot]);
        var writeTool = Assert.IsAssignableFrom<AIFunction>(tools.Single(t => t.Name == "room_write_file"));
        var editTool = Assert.IsAssignableFrom<AIFunction>(tools.Single(t => t.Name == "room_edit_file"));

        var writeResult = (await writeTool.InvokeAsync(new AIFunctionArguments
        {
            ["path"] = "nested/hello.txt",
            ["content"] = "hello world"
        }))?.ToString();
        Assert.Contains("Wrote", writeResult);

        var editResult = (await editTool.InvokeAsync(new AIFunctionArguments
        {
            ["path"] = "nested/hello.txt",
            ["target"] = "world",
            ["replacement"] = "Asterly"
        }))?.ToString();
        Assert.Contains("Edited", editResult);
        Assert.Equal("hello Asterly", File.ReadAllText(Path.Combine(_tempRoot, "nested", "hello.txt")));

        var blocked = (await writeTool.InvokeAsync(new AIFunctionArguments
        {
            ["path"] = "../outside.txt",
            ["content"] = "nope"
        }))?.ToString();
        Assert.Contains("Access denied", blocked);
    }
}
