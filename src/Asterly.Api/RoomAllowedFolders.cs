using System.Text.Json;

namespace Asterly.Api;

/// <summary>An allowed-folder entry that could not be used: the text as stored, empty when the whole value was unreadable.</summary>
public sealed record RoomFolderIssue(string Path, string Reason);

/// <summary>The folders a room can use, and the entries that were dropped. Dropping is correct for the sandbox; being
/// silent about it is not, so every caller gets both halves from one place.</summary>
public sealed record RoomFoldersResult(IReadOnlyList<string> Folders, IReadOnlyList<RoomFolderIssue> Issues);

/// <summary>
/// Reads a room's allowed folders. Settings (<see cref="Endpoints.SkillsEndpoints"/>) and the room's filesystem tools
/// (<see cref="Plugins.RoomFilesystemTools"/>) both go through here so a broken value cannot be reported in one place
/// and quietly ignored in the other. Blank entries are skipped without noise; a value that is not a JSON array of
/// strings, and an entry that is not a usable path, are returned as issues instead of nothing.
/// </summary>
public static class RoomAllowedFolders
{
    /// <summary>Reason for a stored value that is not a JSON array of folder paths.</summary>
    public const string UnreadableReason = "The room's allowed folders could not be read.";

    /// <summary>Reason for a single entry the file system cannot name a folder with.</summary>
    public const string UnusablePathReason = "Not a valid path.";

    /// <summary>Reads the stored JSON; a null, blank or empty-array value is a room with no folders and no complaint.</summary>
    public static RoomFoldersResult Read(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new RoomFoldersResult([], []);
        }

        List<string>? entries;
        try
        {
            entries = JsonSerializer.Deserialize<List<string>>(json);
        }
        catch (JsonException)
        {
            return new RoomFoldersResult([], [new RoomFolderIssue(string.Empty, UnreadableReason)]);
        }

        // "null" parses without error but names no array, so it is the same broken config as "{ not json".
        return entries is null
            ? new RoomFoldersResult([], [new RoomFolderIssue(string.Empty, UnreadableReason)])
            : Read(entries);
    }

    /// <summary>Folders a room can use, each once, with one issue per entry that had to be dropped.</summary>
    public static RoomFoldersResult Read(IEnumerable<string> entries)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var reported = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var folders = new List<string>();
        var issues = new List<RoomFolderIssue>();

        foreach (var entry in entries)
        {
            if (string.IsNullOrWhiteSpace(entry))
            {
                continue;
            }

            if (!TryFullPath(entry, out var full))
            {
                // One entry spelled twice is one problem, so it is reported once: two identical rows would also
                // collide as React keys in the settings list.
                if (reported.Add(entry))
                {
                    issues.Add(new RoomFolderIssue(entry, UnusablePathReason));
                }

                continue;
            }

            // Two spellings of one folder are one folder: compared with the trailing separator dropped, but the folder
            // that gets used is the full form. Trimming a drive or UNC root turns "C:\" into the drive-relative "C:",
            // which Path.Combine resolves against the process working directory.
            if (seen.Add(Path.TrimEndingDirectorySeparator(full)))
            {
                folders.Add(full);
            }
        }

        return new RoomFoldersResult(folders, issues);
    }

    private static bool TryFullPath(string path, out string full)
    {
        full = string.Empty;
        try
        {
            full = Path.GetFullPath(path.Trim());
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }
}
