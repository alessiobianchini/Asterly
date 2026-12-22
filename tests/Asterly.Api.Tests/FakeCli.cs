namespace Asterly.Api.Tests;

/// <summary>
/// Issue 905: the fake CLI used to be a one-liner handed to <c>cmd.exe /c</c>, so what the process
/// actually did depended on how that machine's shell parses <c>&amp;</c>/<c>;</c> sequencing and on any
/// AutoRun hook in the registry. A generated script file run with <c>/d /c</c> drops both dependencies:
/// commands execute strictly in file order, and <c>/d</c> disables AutoRun. Each call gets its own
/// script in a directory this fixture owns, so no other test can create or delete files under it.
/// </summary>
internal static class FakeCli
{
    public static string WorkingDirectory { get; } = CreateWorkingDirectory();

    public static (string Shell, IReadOnlyList<string> Args) Command(string[] windowsLines, string[] posixLines, string? workingDirectory = null)
    {
        var lines = OperatingSystem.IsWindows() ? windowsLines : posixLines;
        var script = Write(lines, workingDirectory ?? WorkingDirectory);
        return OperatingSystem.IsWindows()
            ? ("cmd.exe", ["/d", "/c", script])
            : ("/bin/sh", [script]);
    }

    private static string CreateWorkingDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), $"asterly-fake-cli-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static string Write(string[] lines, string directory)
    {
        var (fileName, prefix, eol) = OperatingSystem.IsWindows()
            ? ($"fake-{Guid.NewGuid():N}.bat", "@echo off", "\r\n")
            : ($"fake-{Guid.NewGuid():N}.sh", "#!/bin/sh", "\n");
        File.WriteAllText(Path.Combine(directory, fileName),
            string.Join(eol, [prefix, .. lines]) + eol);
        return Path.Combine(directory, fileName);
    }
}
