using System.Diagnostics;

namespace Asterly.Api.Tests;

/// <summary>
/// #264: runs a test only when this machine lets a process read a file through a junction it created.
/// Sandboxes that refuse that read make the positive link case fail for environmental reasons, so the test
/// is reported as skipped with a reason instead of sitting permanently red in every local suite run.
/// </summary>
public sealed class JunctionCapableFactAttribute : FactAttribute
{
    public JunctionCapableFactAttribute()
    {
        if (!JunctionCapability.ReadsThroughLink)
        {
            Skip = "Skipped: this OS/sandbox cannot read through a junction it created, so the positive link case proves nothing here (#264).";
        }
    }
}

internal static class JunctionCapability
{
    /// <summary>True when a file created in a directory is readable through a link pointing at that directory.</summary>
    public static bool ReadsThroughLink { get; } = Probe();

    private static bool Probe()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"mafbot-junction-probe-{Guid.NewGuid():N}");
        try
        {
            var real = Path.Combine(dir, "real");
            Directory.CreateDirectory(real);
            File.WriteAllText(Path.Combine(real, "note.txt"), "probe");

            if (!TryCreateLink(Path.Combine(dir, "alias"), real))
            {
                return false;
            }

            return File.ReadAllText(Path.Combine(dir, "alias", "note.txt")) == "probe";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        finally
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private static bool TryCreateLink(string link, string target)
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

        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        // Same fallback the link tests use: a junction needs no developer-mode privilege on Windows.
        using var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
        {
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        });
        process!.WaitForExit();
        return process.ExitCode == 0 && Directory.Exists(link);
    }
}
