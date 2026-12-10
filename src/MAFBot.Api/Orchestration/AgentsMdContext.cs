using System.IO;
using System.Text;

namespace MAFBot.Api.Orchestration;

/// <summary>
/// Where the machine-wide <c>AGENTS.md</c> lives ("AgentsMd:GlobalPath", issue #249). Unset means the per-install
/// file under LocalAppData; a blank value means "no global file at all". Derived from configuration only: nothing
/// is stored in the database.
/// </summary>
public sealed record AgentsMdSettings(string? GlobalFilePath, string DefaultGlobalFilePath)
{
    public static AgentsMdSettings Read(IConfiguration? configuration)
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var defaultPath = Path.Combine(localAppData, "MAFBot", AgentsMdContext.FileName);
        var configured = Environment.ExpandEnvironmentVariables(configuration?["AgentsMd:GlobalPath"] ?? "").Trim();
        return new AgentsMdSettings(configured.Length == 0 ? null : configured, defaultPath);
    }

    /// <summary>The file to read: the configured override, or the per-install default when that exists.</summary>
    public string? EffectiveGlobalFilePath =>
        GlobalFilePath ?? (File.Exists(DefaultGlobalFilePath) ? DefaultGlobalFilePath : null);
}

/// <summary>
/// Reads the <c>AGENTS.md</c> convention files that live inside a room's allowed folders so bots get the
/// repository conventions without anyone copying them into the room settings (#249).
/// Filesystem-derived on purpose: nothing new is stored in the database, and no path outside the folders the
/// room already exposes is ever opened.
/// </summary>
public static class AgentsMdContext
{
    public const string FileName = "AGENTS.md";

    /// <summary>Characters of a single file that reach the prompt; the rest is replaced by a visible notice.</summary>
    public const int MaxFileCharacters = 8_000;

    /// <summary>Files collected across all the room's folders in one turn.</summary>
    public const int MaxFiles = 8;

    /// <summary>Total prompt characters, so a wide workspace cannot silently spend a room's token budget.</summary>
    public const int MaxTotalCharacters = 24_000;

    /// <summary>Directory levels below a root that are scanned; deeper files are conventions nobody will hit.</summary>
    public const int MaxDepth = 3;

    private static readonly string[] IgnoredDirectories =
    [
        "node_modules", "bin", "obj", "dist", "build", "target", "vendor", "packages", ".git", "__pycache__"
    ];

    /// <summary>
    /// Root file first, then nested files breadth-first, so a file that applies to a subtree is stated after the
    /// one it refines. The optional machine-wide file is stated last of all. Returns null when there is nothing
    /// readable to say.
    /// </summary>
    public static string? Compose(IReadOnlyList<string> allowedFolders, string? globalFilePath = null)
    {
        var builder = new StringBuilder();
        var filesRead = 0;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var root in allowedFolders)
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            {
                continue;
            }

            foreach (var path in EnumerateCandidates(root))
            {
                if (!TryAppend(builder, path, ref filesRead, seen, MakeRelative(root, path)))
                {
                    continue;
                }

                if (builder.Length > MaxTotalCharacters)
                {
                    return TruncateTotal(builder);
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(globalFilePath) && File.Exists(globalFilePath))
        {
            TryAppend(builder, globalFilePath, ref filesRead, seen, globalFilePath);
        }

        var composed = builder.ToString().TrimEnd();
        return composed.Length == 0 ? null : composed;
    }

    /// <summary>
    /// Reads one candidate file and appends it under its label, unless it was already collected through another
    /// root or one of the caps is reached. False means "nothing added", which is also how an unreadable file reads.
    /// </summary>
    private static bool TryAppend(
        StringBuilder builder,
        string path,
        ref int filesRead,
        HashSet<string> seen,
        string label)
    {
        if (filesRead >= MaxFiles || builder.Length >= MaxTotalCharacters)
        {
            return false;
        }

        if (!seen.Add(Normalize(path)))
        {
            return false;
        }

        var text = Read(path);
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        filesRead++;
        builder.Append("### ").Append(label).Append('\n');
        if (text.Length > MaxFileCharacters)
        {
            builder.Append(text, 0, MaxFileCharacters)
                .Append("\n\n... (truncated: the file is ").Append(text.Length).Append(" characters)");
        }
        else
        {
            builder.Append(text);
        }

        builder.Append("\n\n");
        return true;
    }

    private static string TruncateTotal(StringBuilder builder)
    {
        builder.Length = MaxTotalCharacters;
        builder.Append("\n... (truncated: the AGENTS.md limit for this room is ")
            .Append(MaxTotalCharacters).Append(" characters)");
        return builder.ToString();
    }

    // Two roots of the same workspace reach one file through different spellings; without a canonical path the
    // same conventions would be paid for twice in the prompt.
    private static string Normalize(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception)
        {
            return path;
        }
    }

    private static IEnumerable<string> EnumerateCandidates(string root)
    {
        yield return Path.Combine(root, FileName);

        var frontier = new List<string> { root };
        for (var depth = 0; depth < MaxDepth && frontier.Count > 0; depth++)
        {
            var next = new List<string>();
            foreach (var directory in frontier)
            {
                string[] children;
                try
                {
                    children = Directory.GetDirectories(directory);
                }
                catch (IOException)
                {
                    continue;
                }
                catch (UnauthorizedAccessException)
                {
                    continue;
                }

                foreach (var child in children.OrderBy(c => c, StringComparer.OrdinalIgnoreCase))
                {
                    var name = Path.GetFileName(child.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                    if (name.Length == 0 || name.StartsWith('.') || Array.IndexOf(IgnoredDirectories, name) >= 0)
                    {
                        continue;
                    }

                    // A link could point the read outside the room's folders, which is exactly what the folder
                    // allow-list forbids: only real directories are descended into.
                    if (!IsRealDirectory(child))
                    {
                        continue;
                    }

                    yield return Path.Combine(child, FileName);
                    next.Add(child);
                }
            }

            frontier = next;
        }
    }

    private static bool IsRealDirectory(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string? Read(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path).Trim() : null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string MakeRelative(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path).Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
        return relative.StartsWith('.') ? path : relative;
    }
}
