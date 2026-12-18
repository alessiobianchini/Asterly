using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace Asterly.Api.Orchestration;

internal interface IEventLogWriter
{
    bool IsApplicationSource(string source);
    void Write(string source, string message, int eventId);
}

internal sealed class WindowsEventLogWriter : IEventLogWriter
{
    public bool IsApplicationSource(string source)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException();
        }

        using var application = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\EventLog\Application")
            ?? throw new InvalidOperationException("The Windows Application event log registry key is unavailable.");
        return application.GetSubKeyNames().Contains(source, StringComparer.OrdinalIgnoreCase);
    }

    public void Write(string source, string message, int eventId)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException();
        }

        EventLog.WriteEntry(source, message, EventLogEntryType.Information, eventId);
    }
}

internal sealed class EventLogAuditSink(
    IConfiguration configuration, ILogger<EventLogAuditSink> logger, IEventLogWriter writer) : IAuditSink
{
    internal const string DefaultSource = "Asterly";
    private readonly string _source = configuration["Audit:EventLog:Source"] ?? DefaultSource;
    private bool _checkedSource;
    private bool _disabled;

    public void Write(AuditForwardedEntry entry)
    {
        if (_disabled)
        {
            return;
        }
        if (!OperatingSystem.IsWindows())
        {
            _disabled = true;
            logger.LogWarning("Windows Event Log audit forwarding is unavailable on this platform.");
            return;
        }

        if (!_checkedSource)
        {
            if (!writer.IsApplicationSource(_source))
            {
                _disabled = true;
                logger.LogWarning("Audit event source is missing or not registered in the Windows Application log; forwarding is disabled.");
                return;
            }
            _checkedSource = true;
        }

        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(entry.Action));
        var eventId = BinaryPrimitives.ReadUInt16BigEndian(digest);
        writer.Write(_source, JsonSerializer.Serialize(entry), eventId);
    }
}
