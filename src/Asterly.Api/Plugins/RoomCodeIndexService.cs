using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace Asterly.Api.Plugins;

public enum RoomIndexState
{
    Idle,
    Indexing,
    Ready,
    Error
}

public sealed record RoomIndexStatus(
    RoomIndexState State,
    int IndexedFileCount,
    DateTimeOffset? LastIndexedAt,
    string? ErrorMessage);

public sealed record RoomCodeSearchHit(
    string FilePath,
    int LineNumber,
    string Excerpt);

/// <summary>
/// Indexes source files in a room's configured allowed folders with ignore rules and incremental refresh.
/// </summary>
public sealed class RoomCodeIndexService
{
    private const long MaxFileBytes = 512 * 1024;

    /// <summary>
    /// Source size one room may index. The lines are kept in memory at roughly twice their size on disk, and a folder
    /// holding a hundred checkouts of one repository took more than 1 GB.
    /// </summary>
    internal long MaxTotalBytes { get; init; } = 64 * 1024 * 1024;

    /// <summary>What one refresh met on its way: folders it could not read, and the size it has indexed so far.</summary>
    private sealed class Walk
    {
        public int SkippedFolders;
        public long Bytes;
        public bool LimitReached;
    }

    private static readonly HashSet<string> ExcludedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".hg", ".svn", "node_modules", "bin", "obj", "dist", "build",
        ".vs", ".vscode", ".idea", ".tokensave", "TestResults", "packages", "__pycache__"
    };

    private static readonly HashSet<string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cs", ".csproj", ".sln", ".ts", ".tsx", ".js", ".jsx", ".mjs", ".cjs",
        ".json", ".md", ".txt", ".yml", ".yaml", ".xml", ".html", ".css", ".scss",
        ".py", ".go", ".rs", ".java", ".kt", ".sql", ".sh", ".ps1", ".razor"
    };

    private static readonly string[] SecretFilePrefixes = [".env"];
    private static readonly HashSet<string> SecretExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".pfx", ".key", ".pem", ".p12", ".jks", ".db", ".sqlite", ".sqlite3"
    };

    private sealed class RoomIndexData
    {
        public RoomIndexState State { get; set; } = RoomIndexState.Idle;
        public DateTimeOffset? LastIndexedAt { get; set; }
        public string? ErrorMessage { get; set; }
        public Dictionary<string, IndexedFileEntry> Files { get; } = new(StringComparer.OrdinalIgnoreCase);
        public object SyncRoot { get; } = new();
    }

    private sealed record IndexedFileEntry(
        DateTime LastWriteUtc,
        long Length,
        string[] Lines);

    private readonly ConcurrentDictionary<Guid, RoomIndexData> _indexes = new();

    public RoomIndexStatus GetStatus(Guid roomId)
    {
        if (!_indexes.TryGetValue(roomId, out var data))
        {
            return new RoomIndexStatus(RoomIndexState.Idle, 0, null, null);
        }

        lock (data.SyncRoot)
        {
            return new RoomIndexStatus(data.State, data.Files.Count, data.LastIndexedAt, data.ErrorMessage);
        }
    }

    public RoomIndexStatus RefreshIndex(Guid roomId, IReadOnlyList<string> allowedFolders)
    {
        var data = _indexes.GetOrAdd(roomId, _ => new RoomIndexData());

        lock (data.SyncRoot)
        {
            data.State = RoomIndexState.Indexing;
            data.ErrorMessage = null;

            try
            {
                var roots = NormalizeRoots(allowedFolders);
                if (roots.Count == 0)
                {
                    data.Files.Clear();
                    data.State = RoomIndexState.Error;
                    data.ErrorMessage = "No valid allowed folders configured for this room.";
                    return new RoomIndexStatus(data.State, 0, data.LastIndexedAt, data.ErrorMessage);
                }

                var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var walk = new Walk();

                foreach (var root in roots)
                {
                    if (!Directory.Exists(root))
                    {
                        data.Files.Clear();
                        data.State = RoomIndexState.Error;
                        data.ErrorMessage = $"Configured folder not found: '{root}'.";
                        return new RoomIndexStatus(data.State, 0, data.LastIndexedAt, data.ErrorMessage);
                    }

                    var ignorePatterns = LoadGitIgnorePatterns(root);
                    IndexDirectory(root, root, roots, ignorePatterns, seenPaths, data.Files, walk);
                }

                // Remove files that no longer exist or are no longer in allowed roots.
                var staleKeys = data.Files.Keys.Where(k => !seenPaths.Contains(k)).ToList();
                foreach (var key in staleKeys)
                {
                    data.Files.Remove(key);
                }

                data.State = RoomIndexState.Ready;
                data.LastIndexedAt = DateTimeOffset.UtcNow;
                // Ready but incomplete: say so, or a search that finds nothing would read as "not in the code".
                data.ErrorMessage = Describe(walk);
                return new RoomIndexStatus(data.State, data.Files.Count, data.LastIndexedAt, data.ErrorMessage);
            }
            catch (Exception ex)
            {
                data.State = RoomIndexState.Error;
                data.ErrorMessage = ex.Message;
                return new RoomIndexStatus(data.State, data.Files.Count, data.LastIndexedAt, data.ErrorMessage);
            }
        }
    }

    public IReadOnlyList<RoomCodeSearchHit> Search(Guid roomId, string query, int maxResults = 20)
    {
        if (string.IsNullOrWhiteSpace(query) || !_indexes.TryGetValue(roomId, out var data))
        {
            return [];
        }

        var cap = Math.Clamp(maxResults, 1, 100);
        var needle = query.Trim();
        var hits = new List<RoomCodeSearchHit>();

        lock (data.SyncRoot)
        {
            foreach (var (path, entry) in data.Files.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
            {
                for (var i = 0; i < entry.Lines.Length; i++)
                {
                    if (entry.Lines[i].Contains(needle, StringComparison.OrdinalIgnoreCase))
                    {
                        var excerpt = entry.Lines[i].Trim();
                        if (excerpt.Length > 200)
                        {
                            excerpt = excerpt[..200] + "...";
                        }

                        hits.Add(new RoomCodeSearchHit(path, i + 1, excerpt));
                        if (hits.Count >= cap)
                        {
                            return hits;
                        }
                    }
                }
            }
        }

        return hits;
    }

    private static List<string> NormalizeRoots(IReadOnlyList<string> allowedFolders)
    {
        var roots = new List<string>();
        foreach (var raw in allowedFolders)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            try
            {
                var full = Path.GetFullPath(raw.Trim());
                if (!roots.Contains(full, StringComparer.OrdinalIgnoreCase))
                {
                    roots.Add(full);
                }
            }
            catch
            {
                // Ignore malformed paths.
            }
        }

        return roots;
    }

    private static List<Regex> LoadGitIgnorePatterns(string root)
    {
        var gitIgnorePath = Path.Combine(root, ".gitignore");
        if (!File.Exists(gitIgnorePath))
        {
            return [];
        }

        var patterns = new List<Regex>();
        foreach (var rawLine in File.ReadLines(gitIgnorePath))
        {
            var line = rawLine.Trim();
            if (string.IsNullOrEmpty(line) || line.StartsWith('#') || line.StartsWith('!'))
            {
                continue;
            }

            var normalized = line.TrimStart('/').TrimEnd('/');
            if (string.IsNullOrEmpty(normalized))
            {
                continue;
            }

            var regexPattern = "^" + Regex.Escape(normalized)
                .Replace(@"\*\*", ".*")
                .Replace(@"\*", "[^/]*")
                .Replace(@"\?", "[^/]") + "(/.*)?$";
            patterns.Add(new Regex(regexPattern, RegexOptions.IgnoreCase | RegexOptions.Compiled));
        }

        return patterns;
    }

    private static bool IsIgnoredByGitIgnore(string root, string fullPath, List<Regex> patterns)
    {
        if (patterns.Count == 0)
        {
            return false;
        }

        var relative = Path.GetRelativePath(root, fullPath).Replace('\\', '/');
        var fileName = Path.GetFileName(fullPath);

        foreach (var pattern in patterns)
        {
            if (pattern.IsMatch(relative) || pattern.IsMatch(fileName))
            {
                return true;
            }
        }

        return false;
    }

    private string? Describe(Walk walk)
    {
        var limit = walk.LimitReached
            ? $"The index reached its size limit of {MaxTotalBytes / (1024 * 1024)} MB and is incomplete: allow a narrower folder."
            : null;
        var skipped = walk.SkippedFolders switch
        {
            0 => null,
            1 => "1 folder could not be read and was skipped.",
            _ => $"{walk.SkippedFolders} folders could not be read and were skipped."
        };
        return limit is not null && skipped is not null ? $"{limit} {skipped}" : limit ?? skipped;
    }

    private void IndexDirectory(
        string root,
        string currentDir,
        IReadOnlyList<string> allowedRoots,
        List<Regex> ignorePatterns,
        HashSet<string> seenPaths,
        Dictionary<string, IndexedFileEntry> files,
        Walk walk)
    {
        if (walk.LimitReached)
        {
            return;
        }

        string[] directories;
        string[] filePaths;
        try
        {
            directories = Directory.GetDirectories(currentDir);
            filePaths = Directory.GetFiles(currentDir);
        }
        // One folder this account cannot read must not cost the room its whole index. The root itself still fails.
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException && currentDir != root)
        {
            walk.SkippedFolders++;
            return;
        }

        foreach (var dir in directories)
        {
            var dirName = Path.GetFileName(dir);
            // A linked folder can lead outside the room's allowed folders (#106) or back to a parent. What it points at
            // inside them is indexed at its real place, so no linked folder is followed.
            if (ExcludedDirectories.Contains(dirName) || IsIgnoredByGitIgnore(root, dir, ignorePatterns) || IsLink(new DirectoryInfo(dir)))
            {
                continue;
            }

            IndexDirectory(root, dir, allowedRoots, ignorePatterns, seenPaths, files, walk);
        }

        foreach (var file in filePaths)
        {
            var fileName = Path.GetFileName(file);
            var ext = Path.GetExtension(file);

            if (SecretFilePrefixes.Any(p => fileName.StartsWith(p, StringComparison.OrdinalIgnoreCase)) ||
                SecretExtensions.Contains(ext) ||
                !SupportedExtensions.Contains(ext) ||
                IsIgnoredByGitIgnore(root, file, ignorePatterns))
            {
                continue;
            }

            try
            {
                var info = new FileInfo(file);
                if (info.Length > MaxFileBytes ||
                    (IsLink(info) && TerminalCommandClassifier.ThroughLinkOutside(file, allowedRoots)))
                {
                    continue;
                }

                if (walk.Bytes + info.Length > MaxTotalBytes)
                {
                    walk.LimitReached = true;
                    return;
                }

                walk.Bytes += info.Length;
                seenPaths.Add(file);

                // Incremental check: skip reading if unchanged.
                if (files.TryGetValue(file, out var existing) &&
                    existing.LastWriteUtc == info.LastWriteTimeUtc &&
                    existing.Length == info.Length)
                {
                    continue;
                }

                var lines = File.ReadAllLines(file);
                files[file] = new IndexedFileEntry(info.LastWriteTimeUtc, info.Length, lines);
            }
            catch
            {
                // Skip unreadable files.
            }
        }
    }

    /// <summary>
    /// True for a symbolic link or junction, and for one that cannot be resolved. A cloud placeholder (OneDrive) is a
    /// reparse point too, but has no target and is an ordinary file or folder here.
    /// </summary>
    private static bool IsLink(FileSystemInfo entry)
    {
        try
        {
            return entry.Attributes.HasFlag(FileAttributes.ReparsePoint) && entry.LinkTarget is not null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }
}
