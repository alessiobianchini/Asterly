using Asterly.Desktop;

namespace Asterly.Desktop.Tests;

public sealed class MachineInstallUpdatePolicyTests
{
    [Fact]
    public void ProgramFilesInstallIsMachineWide()
    {
        var result = GitHubUpdateService.IsInstalledUnderProgramFiles(
            () => @"C:\Program Files\Asterly\Asterly.exe",
            () => @"C:\Program Files");

        Assert.True(result);
    }

    [Fact]
    public void PerUserInstallIsNotMachineWide()
    {
        var result = GitHubUpdateService.IsInstalledUnderProgramFiles(
            () => @"C:\Users\Tester\AppData\Local\Programs\Asterly\Asterly.exe",
            () => @"C:\Program Files");

        Assert.False(result);
    }

    [Fact]
    public void APathWithAProgramFilesPrefixIsNotMachineWide()
    {
        var result = GitHubUpdateService.IsInstalledUnderProgramFiles(
            () => @"C:\Program Files Backup\Asterly\Asterly.exe",
            () => @"C:\Program Files");

        Assert.False(result);
    }

    [Fact]
    public void MissingInstallLocationFailsClosed()
    {
        var result = GitHubUpdateService.IsInstalledUnderProgramFiles(
            () => null,
            () => @"C:\Program Files");

        Assert.True(result);
    }

    [Fact]
    public void InstallerKeepsPerUserModeAsDefaultAndAllowsCommandLineOverride()
    {
        var scriptPath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "..", "installer", "Asterly.iss"));
        var script = File.ReadAllText(scriptPath);

        Assert.Contains("DefaultDirName={autopf}\\{#MyAppName}", script, StringComparison.Ordinal);
        Assert.Contains("PrivilegesRequired=lowest", script, StringComparison.Ordinal);
        Assert.Contains("PrivilegesRequiredOverridesAllowed=commandline", script, StringComparison.Ordinal);
        Assert.Contains("ArchitecturesAllowed=x64compatible", script, StringComparison.Ordinal);
        Assert.Contains("ArchitecturesInstallIn64BitMode=x64compatible", script, StringComparison.Ordinal);
        Assert.Contains("Check: not IsAdminInstallMode", script, StringComparison.Ordinal);
    }
}
