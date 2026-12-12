namespace Asterly.Api.Tests;

/// <summary>
/// #434: runs a test only when this process may create a symbolic link to a file. Without developer mode or
/// elevation the fixture cannot be built, and a link test whose link was never made would pass while proving
/// nothing about the guard. Skipping it is loud; silently passing an unperformed check is not (#264 precedent).
/// </summary>
public sealed class FileLinkCapableFactAttribute : FactAttribute
{
    public FileLinkCapableFactAttribute()
    {
        if (!FileLinkCapability.CanCreate)
        {
            Skip = "Skipped: this OS/sandbox cannot create a symbolic link to a file, so the link case proves nothing here (#434).";
        }
    }
}

internal static class FileLinkCapability
{
    /// <summary>True when a reparse point pointing at a file can be created on this machine.</summary>
    public static bool CanCreate { get; } = Probe();

    /// <summary>Links a file and reports whether the new entry really is a reparse point.</summary>
    public static bool TryCreate(string linkPath, string targetPath)
    {
        try
        {
            File.CreateSymbolicLink(linkPath, targetPath);
            return (new FileInfo(linkPath).Attributes & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool Probe()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"mafbot-filelink-probe-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(dir);
            var target = Path.Combine(dir, "target.txt");
            File.WriteAllText(target, "probe");

            return TryCreate(Path.Combine(dir, "link.txt"), target);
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
}
