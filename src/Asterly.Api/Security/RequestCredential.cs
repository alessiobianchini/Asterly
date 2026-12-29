using Asterly.Api.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Asterly.Api.Security;

/// <summary>
/// The credential that authenticated the current request (issue 1007): the owner token, or one device token.
/// A device label names a device, never a verified person.
/// </summary>
public sealed record RequestCredential(Guid? DeviceId, string? DeviceLabel)
{
    public static readonly RequestCredential Owner = new(null, null);

    public bool IsOwner => DeviceId is null;
}

/// <summary>
/// Scoped holder the authentication middleware fills, so code in the same request scope can read who is calling.
/// Scopes created for background work (a run, a service) never see one: they stay unattributed rather than guessed.
/// </summary>
public sealed class RequestCredentialAccessor
{
    public RequestCredential? Current { get; set; }
}

/// <summary>
/// Stamps <see cref="AuditEntry.DeviceLabel"/> on every audit entry saved in a request made with a device
/// credential, so the many endpoints that write audit entries need no change and none can forget it.
/// An entry that already names a device is left alone.
/// </summary>
internal sealed class DeviceAttributionInterceptor(RequestCredentialAccessor accessor) : SaveChangesInterceptor
{
    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        Stamp(eventData.Context);
        return result;
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        Stamp(eventData.Context);
        return ValueTask.FromResult(result);
    }

    private void Stamp(DbContext? context)
    {
        if (context is null || accessor.Current is not { DeviceLabel: { } label })
        {
            return;
        }

        foreach (var entry in context.ChangeTracker.Entries<AuditEntry>())
        {
            if (entry.State == EntityState.Added && entry.Entity.DeviceLabel is null)
            {
                entry.Entity.DeviceLabel = label;
            }
        }
    }
}
