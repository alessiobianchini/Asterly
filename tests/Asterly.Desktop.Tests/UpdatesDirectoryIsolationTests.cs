using System.Reflection;

namespace Asterly.Desktop.Tests;

/// <summary>
/// Issue #672: the update-download tests wrote and deleted installers in the *real* user updates folder, because
/// <see cref="GitHubUpdateService.DownloadSetupAsync"/> hard-codes that path and offered no way to point it elsewhere.
/// Running the suite next to a live app that was itself downloading an update means colliding on the same .part file,
/// and a cleanup pass can delete a real setup.exe. AGENTS.md ("tests must not touch real user data") forbids it.
/// These two tests pin the contract: the folder must be injectable, and no desktop test may resolve the special folder.
/// </summary>
public sealed class UpdatesDirectoryIsolationTests
{
    // The only literal in this file that mentions the special folder is the pattern itself, split so the source scan
    // below cannot match its own guard.
    private static readonly string ForbiddenApi = "Local" + "ApplicationData";

    [Fact]
    public void NoDesktopTestResolvesTheRealUserFolder()
    {
        var testSources = DesktopTestSourceFiles();

        var offenders = testSources
            .Where(f => Path.GetFileName(f) != nameof(UpdatesDirectoryIsolationTests) + ".cs")
            .Where(f => File.ReadAllText(f).Contains(ForbiddenApi, StringComparison.Ordinal))
            .Select(Path.GetFileName)
            .ToList();

        Assert.Empty(offenders);
    }

    [Fact]
    public void TheInstallerDownloadTakesAnUpdatesDirectoryOverride()
    {
        // Reflection rather than a direct call: the parameter does not exist yet, so a compile-time call would break the
        // build instead of reporting a failing assertion, and a red suite has to say *what* is missing.
        var candidates = typeof(GitHubUpdateService)
            .GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Where(m => m.Name == nameof(GitHubUpdateService.DownloadSetupAsync))
            .ToList();

        Assert.NotEmpty(candidates);

        var injectable = candidates.Any(m => m.GetParameters().Any(p =>
            p.Name == "updatesDirectory" && p.ParameterType == typeof(string)));

        Assert.True(injectable,
            "DownloadSetupAsync writes into the hard-coded %LocalAppData%\\MAFBot\\updates folder, so tests cannot be "
            + "redirected to a temporary directory (#672). Add an optional 'updatesDirectory' parameter defaulting to "
            + "the real path and use it for both the target and the .part file.");
    }

    [Fact]
    public void TheInstallerDownloadTakesARequiredLogSink()
    {
        // #818 review: the prune pass logs an installer it could not delete. Logged through Program.AppendLog directly,
        // that wrote a fake "Update cleanup" line into the machine's own desktop.log on every test run - the leak #234
        // removed from RestartSupervisor by making the sink required rather than defaulted. Pinned by reflection for the
        // same reason as the override above: a defaulted parameter compiles fine and leaks anyway.
        var download = typeof(GitHubUpdateService)
            .GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Single(m => m.Name == nameof(GitHubUpdateService.DownloadSetupAsync));

        var sink = download.GetParameters().SingleOrDefault(p => p.Name == "log");

        Assert.NotNull(sink);
        Assert.Equal(typeof(Action<string>), sink!.ParameterType);
        Assert.False(sink.HasDefaultValue,
            "a log sink that defaults to Program.AppendLog lets a test forget it and write to the real desktop.log "
            + "(#234). Make the parameter required and pass the sink at every call site.");
    }

    /// <summary>
    /// Every .cs file of this test project, located the same way <see cref="UpdateRelaunchTests"/> locates the
    /// installer script. Asserts the enumeration is non-empty so the guard above can never pass vacuously.
    /// </summary>
    private static IReadOnlyList<string> DesktopTestSourceFiles()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var dir = Path.Combine(repoRoot, "tests", "Asterly.Desktop.Tests");

        Assert.True(Directory.Exists(dir), $"test sources were expected at '{dir}' (bin layout changed)");
        var files = Directory.GetFiles(dir, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                     && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .ToList();

        Assert.True(files.Count >= 10, $"only {files.Count} test source files found under '{dir}'");
        return files;
    }
}
