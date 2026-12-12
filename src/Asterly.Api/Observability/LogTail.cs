using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Asterly.Api.Plugins;

namespace Asterly.Api;

public sealed record LogEntry(DateTimeOffset Timestamp, string Level, string Category, string Message);

/// <summary>Reads the entries <see cref="RollingFileLoggerProvider"/> wrote: "[time UTC] [Level] Category: message".</summary>
public static partial class LogTail
{
    public const int MaxEntries = 500;
    private const long MaxBytesPerFile = 6 * 1024 * 1024;

    [GeneratedRegex(@"^\[(\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3}) UTC\] \[(\w+)\] (.*)$")]
    private static partial Regex EntryStart();

    /// <summary>
    /// The newest entries across <paramref name="files"/> (oldest file first), oldest first, filtered by level, text and
    /// time. Messages are redacted. A line that does not start an entry (a stack trace) belongs to the previous entry.
    /// </summary>
    public static IReadOnlyList<LogEntry> Read(
        IEnumerable<string> files,
        IReadOnlySet<string>? levels,
        string? query,
        DateTimeOffset? since,
        int limit)
    {
        var entries = new List<LogEntry>();
        foreach (var file in files)
        {
            entries.AddRange(Parse(ReadText(file)));
        }

        var filtered = entries.Where(e =>
            (levels is null || levels.Count == 0 || levels.Contains(e.Level)) &&
            (since is null || e.Timestamp >= since) &&
            (string.IsNullOrWhiteSpace(query) ||
             e.Message.Contains(query, StringComparison.OrdinalIgnoreCase) ||
             e.Category.Contains(query, StringComparison.OrdinalIgnoreCase)));
        var take = Math.Clamp(limit, 1, MaxEntries);
        return [.. filtered.TakeLast(take).Select(e => e with { Message = SecretRedactor.Redact(e.Message) })];
    }

    internal static IEnumerable<LogEntry> Parse(string text)
    {
        LogEntry? current = null;
        var message = new StringBuilder();

        LogEntry? Flush() => current is null ? null : current with { Message = message.ToString().TrimEnd() };

        foreach (var line in text.Split('\n'))
        {
            var trimmed = line.TrimEnd('\r');
            var match = EntryStart().Match(trimmed);
            if (match.Success)
            {
                if (Flush() is { } done)
                {
                    yield return done;
                }

                var rest = match.Groups[3].Value;
                var split = rest.IndexOf(": ", StringComparison.Ordinal);
                var category = split > 0 ? rest[..split] : string.Empty;
                message.Clear().Append(split > 0 ? rest[(split + 2)..] : rest);
                current = new LogEntry(
                    DateTimeOffset.ParseExact(match.Groups[1].Value, "yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal),
                    match.Groups[2].Value,
                    category,
                    string.Empty);
            }
            else if (current is not null)
            {
                message.Append('\n').Append(trimmed);
            }
        }

        if (Flush() is { } last)
        {
            yield return last;
        }
    }

    private static string ReadText(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length > MaxBytesPerFile)
            {
                stream.Seek(-MaxBytesPerFile, SeekOrigin.End);
            }

            using var reader = new StreamReader(stream, Encoding.UTF8);
            return reader.ReadToEnd();
        }
        catch (IOException)
        {
            return string.Empty;
        }
    }
}
