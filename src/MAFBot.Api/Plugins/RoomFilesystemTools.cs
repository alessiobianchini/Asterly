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
    public static IReadOnlyList<AITool> CreateTools(IReadOnlyList<string> allowedFolders)
    {
        var normalizedRoots = NormalizeRoots(allowedFolders);
        if (normalizedRoots.Count == 0)
        {
            return [];
        }

        return
        [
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
                description: "Search for files by filename pattern inside the room's allowed folders.")
        ];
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

        try
        {
            fullPath = Path.GetFullPath(rawPath.Trim());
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

        var matches = new List<string>();
        var enumOptions = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            MatchCasing = MatchCasing.CaseInsensitive
        };

        foreach (var root in searchRoots)
        {
            foreach (var file in Directory.EnumerateFiles(root, pattern.Trim(), enumOptions))
            {
                matches.Add(file);
                if (matches.Count >= MaxSearchResults)
                {
                    break;
                }
            }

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
}
