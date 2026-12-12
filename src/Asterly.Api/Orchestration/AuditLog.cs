using Asterly.Api.Data;
using Asterly.Api.Plugins;

namespace Asterly.Api.Orchestration;

/// <summary>
/// Builds <see cref="AuditEntry"/> rows. Tool arguments are redacted with the same rules used for plugin
/// configuration (keys containing token/secret/password/apikey/credential...) and truncated.
/// </summary>
internal static class AuditLog
{
    internal const int MaxDetailChars = 4000;
    internal const string SystemActor = "system";

    internal static AuditEntry Create(
        string action,
        Guid? roomId,
        string? botName,
        string target,
        string outcome,
        string? detail,
        string? actor = null,
        string? clientIp = null,
        Guid? runId = null) => new()
    {
        Id = Guid.NewGuid(),
        CreatedAt = DateTimeOffset.UtcNow,
        Action = action,
        ChatRoomId = roomId,
        RunId = runId,
        BotName = botName,
        Target = target,
        Outcome = outcome,
        Detail = Truncate(detail ?? string.Empty),
        Actor = actor,
        OsUser = Environment.UserName,
        ClientIp = clientIp
    };

    internal static string RedactArguments(IDictionary<string, object?>? arguments) =>
        SecretRedactor.RedactArguments(arguments);

    private static string Truncate(string value) =>
        value.Length > MaxDetailChars ? value[..MaxDetailChars] + "..." : value;
}
