using System.Globalization;
using Asterly.Api.Data;
using Asterly.Api.Orchestration;
using Microsoft.EntityFrameworkCore;

namespace Asterly.Api.Bridges;

public sealed class ChatBridgeAudit(IServiceScopeFactory scopeFactory) : IChatBridgeAudit
{
    private static readonly SemaphoreSlim RefusalLock = new(1, 1);
    private static readonly TimeSpan RefusalInterval = TimeSpan.FromHours(1);

    public async Task RecordAsync(string action, Guid? roomId, long chatId, bool refused, CancellationToken ct)
    {
        if (refused)
        {
            await RefusalLock.WaitAsync(ct);
        }

        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
            var target = chatId.ToString(CultureInfo.InvariantCulture);
            if (refused)
            {
                var cutoff = DateTimeOffset.UtcNow - RefusalInterval;
                var alreadyRecorded = await db.AuditEntries.AsNoTracking()
                    .AnyAsync(entry => entry.Actor == "Telegram" && entry.Target == target &&
                                       entry.Outcome == "refused" && entry.Action.StartsWith("telegram.") &&
                                       entry.CreatedAt > cutoff, ct);
                if (alreadyRecorded)
                {
                    return;
                }
            }

            db.AuditEntries.Add(AuditLog.Create(
                $"telegram.{action}", roomId, null, target, refused ? "refused" : "accepted",
                $"source=Telegram; chatId={target}", actor: "Telegram"));
            await db.SaveChangesAsync(ct);
        }
        finally
        {
            if (refused)
            {
                RefusalLock.Release();
            }
        }
    }
}
