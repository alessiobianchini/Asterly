using System.ComponentModel;
using System.Text;
using Microsoft.Extensions.AI;

namespace MAFBot.Api.Plugins;

/// <summary>
/// Built-in, MCP-free filesystem tools scoped to a room's configured allowed folders.
/// </summary>
public static class RoomFilesystemTools
{
    private const int DefaultMaxReadLines = 200;
    private const int MaxReadLinesCap = 500;
    private const int MaxSearchResults = 100;

    /// <summary>
    /// Creates read-only filesystem <see cref="AITool"/> instances restricted to <paramref name="allowedFolders"/>.
    /// Returns an empty list if no valid folders are provided.
    /// </summary>
    public static IReadOnlyList<AITool> CreateTools(
        IReadOnlyList<string> allowedFolders,
        RoomCodeIndexService? indexService = null,
        Guid? roomId = null)
    {
        var normalizedRoots = NormalizeRoots(allowedFolders);
        if (normalizedRoots.Count == 0)
        {
            return [];
        }

        var tools = new List<AITool>
        {
            AIFunctionFactory.Create(
                ([Description("Directory path to list, or omit/empty to list the room's allowed root folders.")] string? path = null) =>
                    ListDirectory(normalizedRoots, path),
                name: "room_list_directory",
                description: "List files and subdirectories inside one of the room's allowed folders."),

            AIFunctionFactory.Create(
                ([Description("Path to the file to read (must be inside an allowed folder).")] string path,
                 [Description("1-based starting line number (default 1).")] int startLine = 1,
                 [Description("Maximum number of lines to return (default 200, max 500).")] int maxLines = DefaultMaxReadLines) =>
                    ReadFile(normalizedRoots, path, startLine, maxLines),
                name: "room_read_file",
                description: "Read the contents of a text file inside one of the room's allowed folders."),

            AIFunctionFactory.Create(
                ([Description("Filename wildcard pattern (e.g. *.cs, *Settings*).")] string pattern,
                 [Description("Optional directory path to search within; omit to search all allowed folders.")] string? path = null) =>
                    SearchFiles(normalizedRoots, pattern, path),
                name: "room_search_files",
                description: "Search for files by filename pattern inside the room's allowed folders."),

            AIFunctionFactory.Create(
                ([Description("Path to the file to create or overwrite (must be inside an allowed folder).")] string path,
                 [Description("Full text content to write to the file.")] string content) =>
                    WriteFile(normalizedRoots, path, content),
                name: "room_write_file",
                description: "Create or overwrite a text file inside one of the room's allowed folders."),

            AIFunctionFactory.Create(
                ([Description("Path to the existing file to edit (must be inside an allowed folder).")] string path,
                 [Description("Exact text sequence to replace.")] string target,
                 [Description("Replacement text.")] string replacement) =>
                    EditFile(normalizedRoots, path, target, replacement),
                name: "room_edit_file",
                description: "Replace a specific text block in an existing file inside one of the room's allowed folders.")
        };

        if (indexService is not null && roomId.HasValue)
        {
            var id = roomId.Value;
            tools.Add(AIFunctionFactory.Create(
                ([Description("Text or symbol to search for in the room's indexed source code.")] string query,
                 [Description("Maximum number of matching lines to return (default 20, max 100).")] int maxResults = 20) =>
                    SearchIndexedCode(indexService, id, normalizedRoots, query, maxResults),
                name: "room_search_code",
                description: "Search indexed source code in the room's allowed folders and return file paths with line excerpts."));
        }

        return tools;
    }

    private static string SearchIndexedCode(
        RoomCodeIndexService indexService,
        Guid roomId,
        IReadOnlyList<string> roots,
        string query,
        int maxResults)
    {
        var status = indexService.GetStatus(roomId);
        if (status.State == RoomIndexState.Idle)
        {
            status = indexService.RefreshIndex(roomId, roots);
        }

        if (status.State == RoomIndexState.Error)
        {
            return $"Code index unavailable: {status.ErrorMessage}";
        }

        var hits = indexService.Search(roomId, query, maxResults);
        if (hits.Count == 0)
        {
            return $"No indexed code matches for '{query}'.";
        }

        var sb = new StringBuilder();
        foreach (var hit in hits)
        {
            sb.AppendLine($"{hit.FilePath}:{hit.LineNumber}: {hit.Excerpt}");
        }
        return sb.ToString().TrimEnd();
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

    private static bool TryResolveAllowedPath(IReadOnlyList<string> roots, string rawPath, out string fullPath, out string? error)
    {
        fullPath = string.Empty;
        error = null;

        if (string.IsNullOrWhiteSpace(rawPath))
        {
            error = "Path cannot be empty.";
            return false;
        }

        var trimmed = rawPath.Trim();
        try
        {
            if (Path.IsPathRooted(trimmed))
            {
                fullPath = Path.GetFullPath(trimmed);
            }
            else
            {
                fullPath = Path.GetFullPath(trimmed, roots[0]);
                foreach (var root in roots)
                {
                    var candidate = Path.GetFullPath(trimmed, root);
                    if (File.Exists(candidate) || Directory.Exists(candidate))
                    {
                        fullPath = candidate;
                        break;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            error = $"Invalid path '{rawPath}': {ex.Message}";
            return false;
        }

        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        foreach (var root in roots)
        {
            var rootWithSep = root.EndsWith(Path.DirectorySeparatorChar) || root.EndsWith(Path.AltDirectorySeparatorChar)
                ? root
                : root + Path.DirectorySeparatorChar;

            if (string.Equals(fullPath, root, comparison) ||
                fullPath.StartsWith(rootWithSep, comparison))
            {
                // #106: a symlink or junction below the root must not lead outside the allowed folders.
                // #270: both non-clear states are denied, but an unreadable link target is not "outside", and naming a
                // root it allegedly escaped would point the operator at permissions that are already correct.
                var linkState = TerminalCommandClassifier.CheckLinks(fullPath, roots);
                if (linkState == TerminalCommandClassifier.LinkState.Unresolvable)
                {
                    error = $"Access denied: cannot resolve the link target of '{rawPath}'.";
                    return false;
                }

                if (linkState == TerminalCommandClassifier.LinkState.Outside)
                {
                    break;
                }

                return true;
            }
        }

        error = $"Access denied: '{rawPath}' is outside the room's allowed folders.";
        return false;
    }

    private static string ListDirectory(IReadOnlyList<string> roots, string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            var sb = new StringBuilder();
            sb.AppendLine("Allowed room folders:");
            foreach (var root in roots)
            {
                var exists = Directory.Exists(root) ? "" : " (not found)";
                sb.AppendLine($"- {root}{exists}");
            }
            return sb.ToString().TrimEnd();
        }

        if (!TryResolveAllowedPath(roots, path, out var fullPath, out var error))
        {
            return error!;
        }

        if (!Directory.Exists(fullPath))
        {
            return $"Directory not found: '{fullPath}'.";
        }

        var output = new StringBuilder();
        output.AppendLine($"Directory: {fullPath}");

        foreach (var dir in Directory.EnumerateDirectories(fullPath).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
        {
            output.AppendLine($"[DIR]  {Path.GetFileName(dir)}");
        }

        foreach (var file in Directory.EnumerateFiles(fullPath).OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            output.AppendLine($"[FILE] {Path.GetFileName(file)}");
        }

        return output.ToString().TrimEnd();
    }

    private static string ReadFile(IReadOnlyList<string> roots, string path, int startLine, int maxLines)
    {
        if (!TryResolveAllowedPath(roots, path, out var fullPath, out var error))
        {
            return error!;
        }

        if (!File.Exists(fullPath))
        {
            return $"File not found: '{fullPath}'.";
        }

        var effectiveStart = Math.Max(1, startLine);
        var effectiveMax = Math.Clamp(maxLines, 1, MaxReadLinesCap);

        var sb = new StringBuilder();
        var lineNum = 0;
        var count = 0;
        var truncated = false;

        foreach (var line in File.ReadLines(fullPath))
        {
            lineNum++;
            if (lineNum < effectiveStart)
            {
                continue;
            }

            if (count >= effectiveMax)
            {
                truncated = true;
                break;
            }

            sb.AppendLine($"{lineNum}: {line}");
            count++;
        }

        if (count == 0)
        {
            return $"File '{fullPath}' has no lines starting at line {effectiveStart}.";
        }

        if (truncated)
        {
            sb.AppendLine($"... (truncated after {effectiveMax} lines; pass startLine={effectiveStart + effectiveMax} to continue)");
        }

        return sb.ToString().TrimEnd();
    }

    private static string SearchFiles(IReadOnlyList<string> roots, string pattern, string? path)
    {
        if (string.IsNullOrWhiteSpace(pattern))
        {
            return "Search pattern cannot be empty.";
        }

        var searchRoots = new List<string>();
        if (string.IsNullOrWhiteSpace(path))
        {
            searchRoots.AddRange(roots.Where(Directory.Exists));
        }
        else
        {
            if (!TryResolveAllowedPath(roots, path, out var fullPath, out var error))
            {
                return error!;
            }
            if (!Directory.Exists(fullPath))
            {
                return $"Directory not found: '{fullPath}'.";
            }
            searchRoots.Add(fullPath);
        }

        var normalizedPattern = pattern.Trim().Replace('\\', '/').TrimStart('/');
        if (normalizedPattern.StartsWith("./", StringComparison.Ordinal))
        {
            normalizedPattern = normalizedPattern[2..];
        }

        var matchRelativePath = normalizedPattern.Contains('/');
        var regexPattern = "^" + System.Text.RegularExpressions.Regex.Escape(normalizedPattern)
            .Replace(@"\*\*/", "(?:.+/)?")
            .Replace(@"\*\*", ".*")
            .Replace(@"\*", "[^/]*")
            .Replace(@"\?", "[^/]") + "$";
        var globRegex = new System.Text.RegularExpressions.Regex(
            regexPattern,
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

        var matches = new List<string>();
        foreach (var root in searchRoots)
        {
            EnumerateMatchingFiles(root, root, globRegex, matchRelativePath, matches);
            if (matches.Count >= MaxSearchResults)
            {
                break;
            }
        }

        if (matches.Count == 0)
        {
            return $"No files matching '{pattern}' found.";
        }

        var sb = new StringBuilder();
        foreach (var match in matches)
        {
            sb.AppendLine(match);
        }

        if (matches.Count >= MaxSearchResults)
        {
            sb.AppendLine($"... (results capped at {MaxSearchResults})");
        }

        return sb.ToString().TrimEnd();
    }

    private static readonly HashSet<string> ExcludedSearchDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", "node_modules", "bin", "obj", "dist", ".vs", ".idea", "TestResults", "__pycache__"
    };

    private static void EnumerateMatchingFiles(
        string root,
        string currentDir,
        System.Text.RegularExpressions.Regex globRegex,
        bool matchRelativePath,
        List<string> matches)
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(currentDir))
            {
                if (TerminalCommandClassifier.ThroughLinkOutside(file, [root]))
                {
                    continue;
                }

                var candidate = matchRelativePath
                    ? Path.GetRelativePath(root, file).Replace('\\', '/')
                    : Path.GetFileName(file);
                if (globRegex.IsMatch(candidate))
                {
                    matches.Add(file);
                    if (matches.Count >= MaxSearchResults)
                    {
                        return;
                    }
                }
            }

            foreach (var dir in Directory.EnumerateDirectories(currentDir))
            {
                if (ExcludedSearchDirs.Contains(Path.GetFileName(dir)) ||
                    TerminalCommandClassifier.ThroughLinkOutside(dir, [root]))
                {
                    continue;
                }

                EnumerateMatchingFiles(root, dir, globRegex, matchRelativePath, matches);
                if (matches.Count >= MaxSearchResults)
                {
                    return;
                }
            }
        }
        catch (UnauthorizedAccessException)
        {
            // Skip inaccessible directories.
        }
        catch (DirectoryNotFoundException)
        {
            // Skip vanished directories.
        }
    }

    private static string WriteFile(IReadOnlyList<string> roots, string path, string content)
    {
        if (!TryResolveAllowedPath(roots, path, out var fullPath, out var error))
        {
            return error!;
        }

        var dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        File.WriteAllText(fullPath, content ?? string.Empty, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return $"Wrote '{fullPath}' ({(content ?? string.Empty).Length} chars).";
    }

    private static string EditFile(IReadOnlyList<string> roots, string path, string target, string replacement)
    {
        if (!TryResolveAllowedPath(roots, path, out var fullPath, out var error))
        {
            return error!;
        }

        if (!File.Exists(fullPath))
        {
            return $"File not found: '{fullPath}'.";
        }

        if (string.IsNullOrEmpty(target))
        {
            return "Target text cannot be empty.";
        }

        var existing = File.ReadAllText(fullPath);
        if (!existing.Contains(target, StringComparison.Ordinal))
        {
            return $"Target text not found in '{fullPath}'. Read the file first to match exact text and whitespace.";
        }

        var updated = existing.Replace(target, replacement ?? string.Empty, StringComparison.Ordinal);
        File.WriteAllText(fullPath, updated, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return $"Edited '{fullPath}'.";
    }
}
