using System.IO;
using System.Security.Cryptography;
using System.Text;
using MAFBot.Api.Plugins;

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
/// repository conventions without anyone copying them into the settings (#249).
/// Filesystem-derived on purpose: nothing new is stored in the database, and only ordinary files inside the
/// folders the room already exposes are opened - a link is never followed, the text is size-capped before it
/// is read and redacted before it reaches the prompt (review of PR #422).
/// </summary>
public static class AgentsMdContext
{
    public const string FileName = "AGENTS.md";

    /// <summary>Characters of a single file that reach the prompt; the rest is replaced by a visible notice.</summary>
    public const int MaxFileCharacters = 8_000;

    /// <summary>Disk size of a file that is still worth opening; a bigger one is never read into memory.</summary>
    public const long MaxFileBytes = 256 * 1024;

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
        var collected = new Collection();

        foreach (var root in allowedFolders)
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            {
                continue;
            }

            foreach (var path in EnumerateCandidates(root))
            {
                if (!collected.TryAppend(path, MakeRelative(root, path)))
                {
                    continue;
                }

                if (collected.IsOverTotalCap)
                {
                    return collected.TruncateTotal();
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(globalFilePath))
        {
            collected.TryAppend(globalFilePath, globalFilePath);
        }

        return collected.ToPromptOrNothing();
    }

    /// <summary>The files gathered in one turn, with the caps and the de-duplication stated in the constants.</summary>
    private sealed class Collection
    {
        private readonly StringBuilder _builder = new();
        private readonly HashSet<string> _seenPaths = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _seenContent = new(StringComparer.Ordinal);
        private int _filesRead;

        public bool IsOverTotalCap => _builder.Length > MaxTotalCharacters;

        /// <summary>
        /// Reads one candidate file and appends it under its label, unless it was already collected through
        /// another root, states the same conventions as a file already added, or breaks one of the caps. False
        /// means "nothing added", which is also how an unreadable file reads.
        /// </summary>
        public bool TryAppend(string path, string label)
        {
            if (_filesRead >= MaxFiles || _builder.Length >= MaxTotalCharacters)
            {
                return false;
            }

            if (!_seenPaths.Add(Normalize(path)) || !IsAnOrdinaryFileWithinTheSizeCap(path))
            {
                return false;
            }

            var text = Read(path);
            if (string.IsNullOrWhiteSpace(text))
            {
                return false;
            }

            // A workspace with one worktree per issue holds the same file several times, and two roots can reach
            // it through different spellings; the prompt pays for those conventions once (#422 review).
            if (!_seenContent.Add(ContentHash(text)))
            {
                return false;
            }

            _filesRead++;
            _builder.Append("### ").Append(label).Append('\n');
            AppendFileBody(_builder, text);
            _builder.Append("\n\n");
            return true;
        }

        public string? ToPromptOrNothing()
        {
            var composed = _builder.ToString().TrimEnd();
            return composed.Length == 0 ? null : composed;
        }

        public string TruncateTotal()
        {
            _builder.Length = MaxTotalCharacters;
            _builder.Append("\n... (truncated: the AGENTS.md limit for this room is ")
                .Append(MaxTotalCharacters).Append(" characters)");
            return _builder.ToString();
        }

        private static void AppendFileBody(StringBuilder builder, string text)
        {
            // These files are authored by whoever owns the repository, with the same carelessness a shell command
            // or a log line is written with, so they get the redaction every other free text gets.
            var redacted = SecretRedactor.Redact(text);
            if (redacted.Length > MaxFileCharacters)
            {
                builder.Append(redacted, 0, MaxFileCharacters)
                    .Append("\n\n... (truncated: the file is ").Append(redacted.Length).Append(" characters)");
            }
            else
            {
                builder.Append(redacted);
            }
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

        private static string ContentHash(string text) =>
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

        // A link is not the room's own file: following it reads whatever it points at, which is exactly what the
        // folder allow-list forbids. The size is taken from the directory entry so an oversized file is never
        // loaded before it is dropped.
        private static bool IsAnOrdinaryFileWithinTheSizeCap(string path)
        {
            try
            {
                return !IsLinkOrTooBig(new FileInfo(path));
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
                return File.ReadAllText(path).Trim();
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

                    // A link could point the scan outside the room's folders, which is exactly what the folder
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

    // Both answers come from the directory entry alone: a link is never traversed (Windows would refuse to cross
    // an untrusted mount point, which would make a content read pass for the wrong reason) and an oversized file
    // is never loaded into memory before the cap rejects it. Internal so a test pins the guard, not the OS.
    internal static bool IsLinkOrTooBig(FileInfo file)
    {
        return (file.Attributes & FileAttributes.ReparsePoint) != 0 || file.Length > MaxFileBytes;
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

    private static string MakeRelative(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path).Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
        return relative.StartsWith('.') ? path : relative;
    }
}
