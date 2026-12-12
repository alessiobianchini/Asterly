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
                    IndexDirectory(root, root, ignorePatterns, seenPaths, data.Files);
                }

                // Remove files that no longer exist or are no longer in allowed roots.
                var staleKeys = data.Files.Keys.Where(k => !seenPaths.Contains(k)).ToList();
                foreach (var key in staleKeys)
                {
                    data.Files.Remove(key);
                }

                data.State = RoomIndexState.Ready;
                data.LastIndexedAt = DateTimeOffset.UtcNow;
                return new RoomIndexStatus(data.State, data.Files.Count, data.LastIndexedAt, null);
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

    private static void IndexDirectory(
        string root,
        string currentDir,
        List<Regex> ignorePatterns,
        HashSet<string> seenPaths,
        Dictionary<string, IndexedFileEntry> files)
    {
        foreach (var dir in Directory.EnumerateDirectories(currentDir))
        {
            var dirName = Path.GetFileName(dir);
            if (ExcludedDirectories.Contains(dirName) || IsIgnoredByGitIgnore(root, dir, ignorePatterns))
            {
                continue;
            }

            IndexDirectory(root, dir, ignorePatterns, seenPaths, files);
        }

        foreach (var file in Directory.EnumerateFiles(currentDir))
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
                if (info.Length > MaxFileBytes)
                {
                    continue;
                }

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
}
