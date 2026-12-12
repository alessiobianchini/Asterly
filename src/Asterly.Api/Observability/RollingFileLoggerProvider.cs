using System.Text;

namespace Asterly.Api;

/// <summary>
/// Lightweight thread-safe file logger that persists warning/error entries and rotates when exceeding <see cref="MaxFileBytes"/>.
/// </summary>
public sealed class RollingFileLoggerProvider(
    string filePath,
    LogLevel minLevel = LogLevel.Warning,
    long maxFileBytes = 5 * 1024 * 1024) : ILoggerProvider
{
    private readonly string _filePath = filePath;
    private readonly LogLevel _minLevel = minLevel;
    private readonly long _maxFileBytes = maxFileBytes;
    private readonly object _sync = new();

    public ILogger CreateLogger(string categoryName) => new FileLogger(this, categoryName);

    public void Dispose()
    {
    }

    internal void Write(string category, LogLevel level, EventId eventId, string message, Exception? exception)
    {
        if (level < _minLevel || level == LogLevel.None)
        {
            return;
        }

        var sb = new StringBuilder();
        sb.Append('[').Append(DateTimeOffset.UtcNow.ToString("yyyy-MM-dd HH:mm:ss.fff 'UTC'")).Append("] ");
        sb.Append('[').Append(level).Append("] ");
        sb.Append(category);
        if (eventId.Id != 0)
        {
            sb.Append('(').Append(eventId.Id).Append(')');
        }
        sb.Append(": ").AppendLine(message);
        if (exception is not null)
        {
            sb.AppendLine(exception.ToString());
        }

        lock (_sync)
        {
            try
            {
                var dir = Path.GetDirectoryName(_filePath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                if (File.Exists(_filePath) && new FileInfo(_filePath).Length >= _maxFileBytes)
                {
                    var backupPath = _filePath + ".1";
                    File.Move(_filePath, backupPath, overwrite: true);
                }

                File.AppendAllText(_filePath, sb.ToString(), Encoding.UTF8);
            }
            catch
            {
                // Never crash the host on logging I/O failure.
            }
        }
    }

    private sealed class FileLogger(RollingFileLoggerProvider owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= owner._minLevel && logLevel != LogLevel.None;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
            {
                return;
            }

            var message = formatter(state, exception);
            if (string.IsNullOrEmpty(message) && exception is null)
            {
                return;
            }

            owner.Write(category, logLevel, eventId, message, exception);
        }
    }
}
