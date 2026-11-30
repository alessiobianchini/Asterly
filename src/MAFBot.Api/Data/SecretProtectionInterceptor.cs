using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace MAFBot.Api.Data;

/// <summary>
/// Keeps secrets decrypted in memory and encrypted in the database: decrypts on materialization,
/// encrypts the changed secret columns just before SaveChanges and restores the plaintext afterwards.
/// A single shared instance: EF Core keys its internal service provider on materialization interceptors,
/// so the protector is resolved from the context's application services instead of being injected.
/// Contexts built without DI (no <see cref="SecretProtector"/>) are left untouched.
/// </summary>
public sealed class SecretProtectionInterceptor : SaveChangesInterceptor, IMaterializationInterceptor
{
    public static readonly SecretProtectionInterceptor Instance = new();

    private SecretProtectionInterceptor()
    {
    }

    private static SecretProtector? ResolveProtector(DbContext? context) =>
        context?.GetService<IDbContextOptions>()
            .FindExtension<CoreOptionsExtension>()?
            .ApplicationServiceProvider?
            .GetService<SecretProtector>();

    private readonly ConditionalWeakTable<DbContext, List<(PropertyEntry Property, string? Plain)>> _pending = new();

    public object InitializedInstance(MaterializationInterceptionData materializationData, object entity)
    {
        if (entity is not (LlmEndpoint or BotDefinition or PluginRegistryEntry) ||
            ResolveProtector(materializationData.Context) is not { } protector)
        {
            return entity;
        }

        switch (entity)
        {
            case LlmEndpoint endpoint:
                endpoint.ApiKey = protector.Unprotect(endpoint.ApiKey) ?? string.Empty;
                break;
            case BotDefinition bot:
                bot.ApiKeyOverride = protector.Unprotect(bot.ApiKeyOverride);
                break;
            case PluginRegistryEntry plugin:
                plugin.ConfigJson = protector.UnprotectConfigJson(plugin.ConfigJson);
                break;
        }

        return entity;
    }

    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        Encrypt(eventData.Context);
        return result;
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        Encrypt(eventData.Context);
        return ValueTask.FromResult(result);
    }

    public override int SavedChanges(SaveChangesCompletedEventData eventData, int result)
    {
        Restore(eventData.Context, saved: true);
        return result;
    }

    public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
    {
        Restore(eventData.Context, saved: true);
        return ValueTask.FromResult(result);
    }

    public override void SaveChangesFailed(DbContextErrorEventData eventData) => Restore(eventData.Context, saved: false);

    public override Task SaveChangesFailedAsync(DbContextErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        Restore(eventData.Context, saved: false);
        return Task.CompletedTask;
    }

    private void Encrypt(DbContext? context)
    {
        if (ResolveProtector(context) is not { } protector)
        {
            return;
        }

        context!.ChangeTracker.DetectChanges();
        var restores = new List<(PropertyEntry, string?)>();
        foreach (var entry in context.ChangeTracker.Entries())
        {
            if (entry.State is not (EntityState.Added or EntityState.Modified))
            {
                continue;
            }

            var (property, isJson) = entry.Entity switch
            {
                LlmEndpoint => (entry.Property(nameof(LlmEndpoint.ApiKey)), false),
                BotDefinition => (entry.Property(nameof(BotDefinition.ApiKeyOverride)), false),
                PluginRegistryEntry => (entry.Property(nameof(PluginRegistryEntry.ConfigJson)), true),
                _ => ((PropertyEntry?)null, false)
            };

            if (property is null || (entry.State == EntityState.Modified && !property.IsModified))
            {
                continue;
            }

            var plain = (string?)property.CurrentValue;
            var stored = isJson ? protector.ProtectConfigJson(plain) : protector.Protect(plain);
            if (!string.Equals(stored, plain, StringComparison.Ordinal))
            {
                property.CurrentValue = stored;
                restores.Add((property, plain));
            }
        }

        if (restores.Count > 0)
        {
            _pending.AddOrUpdate(context, restores);
        }
    }

    private void Restore(DbContext? context, bool saved)
    {
        if (context is null || !_pending.TryGetValue(context, out var restores))
        {
            return;
        }

        _pending.Remove(context);
        foreach (var (property, plain) in restores)
        {
            property.CurrentValue = plain;
            if (saved)
            {
                // The database now holds the ciphertext; the in-memory plaintext is not a pending change.
                property.OriginalValue = plain;
                property.IsModified = false;
            }
        }
    }
}
