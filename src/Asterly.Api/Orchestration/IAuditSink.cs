namespace Asterly.Api.Orchestration;

internal interface IAuditSink
{
    void Write(AuditForwardedEntry entry);
}

internal sealed record AuditForwardedEntry(
    DateTimeOffset Timestamp,
    string Action,
    string Target,
    string Outcome,
    string? Bot,
    string? Actor,
    Guid? RoomId,
    Guid? RunId,
    string? Device = null);
