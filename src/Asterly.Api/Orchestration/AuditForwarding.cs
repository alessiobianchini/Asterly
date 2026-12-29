using System.Data.Common;
using Asterly.Api.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Asterly.Api.Orchestration;

internal sealed class AuditForwarder(IAuditSink sink, IConfiguration configuration, ILogger<AuditForwarder> logger)
{
    private readonly bool _enabled = IsEnabled(configuration);
    private readonly Lock _gate = new();
    private bool _failed;

    internal bool Enabled => _enabled;

    internal static bool IsEnabled(IConfiguration configuration) =>
        AuditForwardingPolicy.IsForced(configuration) || configuration.GetValue<bool>(AuditForwardingPolicy.EnabledKey);

    internal void Forward(IEnumerable<AuditEntry> entries)
    {
        if (!_enabled)
        {
            return;
        }

        lock (_gate)
        {
            foreach (var entry in entries)
            {
                try
                {
                    sink.Write(AuditLog.Forwardable(entry));
                    _failed = false;
                }
                catch (Exception ex)
                {
                    ReportFailure(ex);
                }
            }
        }
    }

    internal void ReportFailure(Exception exception)
    {
        lock (_gate)
        {
            if (!_failed)
            {
                logger.LogWarning("Audit event forwarding failed ({ExceptionType}); database audit remains available.",
                    exception.GetType().Name);
                _failed = true;
            }
        }
    }
}

internal sealed class AuditForwardingState(AuditForwarder forwarder)
{
    private List<AuditEntry> _saving = [];
    private readonly Dictionary<Guid, List<AuditEntry>> _transactions = [];
    private readonly HashSet<Guid> _savepointRollbacks = [];

    internal void Saving(DbContext? context)
    {
        _saving = forwarder.Enabled && context is not null
            ? context.ChangeTracker.Entries<AuditEntry>().Where(e => e.State == EntityState.Added)
                .Select(e => Snapshot(e.Entity)).ToList()
            : [];
    }

    internal void Saved(DbContext? context)
    {
        if (context?.Database.CurrentTransaction?.TransactionId is { } transactionId)
        {
            if (!_transactions.TryGetValue(transactionId, out var pending))
            {
                _transactions[transactionId] = pending = [];
            }
            pending.AddRange(_saving);
        }
        else
        {
            forwarder.Forward(_saving);
        }
        _saving = [];
    }

    internal void SaveFailed() => _saving = [];

    internal void Committed(Guid transactionId)
    {
        _savepointRollbacks.Remove(transactionId);
        if (_transactions.Remove(transactionId, out var entries))
        {
            forwarder.Forward(entries);
        }
    }

    internal void RolledBack(Guid transactionId)
    {
        _savepointRollbacks.Remove(transactionId);
        _transactions.Remove(transactionId);
    }

    internal void SavepointRolledBack(Guid transactionId) => _savepointRollbacks.Add(transactionId);

    internal void PrepareCommit(DbTransaction transaction, Guid transactionId)
    {
        if (!_savepointRollbacks.Remove(transactionId) || !_transactions.TryGetValue(transactionId, out var entries))
        {
            return;
        }

        try
        {
            using var command = CreateExistsCommand(transaction);
            foreach (var entry in entries.ToArray())
            {
                command.Parameters[0].Value = entry.Id;
                if (command.ExecuteScalar() is null)
                {
                    entries.Remove(entry);
                }
            }
        }
        catch (Exception ex)
        {
            _transactions.Remove(transactionId);
            forwarder.ReportFailure(ex);
        }
    }

    internal async Task PrepareCommitAsync(DbTransaction transaction, Guid transactionId, CancellationToken cancellationToken)
    {
        if (!_savepointRollbacks.Remove(transactionId) || !_transactions.TryGetValue(transactionId, out var entries))
        {
            return;
        }

        try
        {
            await using var command = CreateExistsCommand(transaction);
            foreach (var entry in entries.ToArray())
            {
                command.Parameters[0].Value = entry.Id;
                if (await command.ExecuteScalarAsync(cancellationToken) is null)
                {
                    entries.Remove(entry);
                }
            }
        }
        catch (Exception ex)
        {
            _transactions.Remove(transactionId);
            forwarder.ReportFailure(ex);
        }
    }

    private static DbCommand CreateExistsCommand(DbTransaction transaction)
    {
        var command = transaction.Connection!.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT 1 FROM \"AuditEntries\" WHERE \"Id\" = @id";
        var parameter = command.CreateParameter();
        parameter.ParameterName = "@id";
        command.Parameters.Add(parameter);
        return command;
    }

    private static AuditEntry Snapshot(AuditEntry entry) => new()
    {
        Id = entry.Id,
        CreatedAt = entry.CreatedAt,
        Action = entry.Action,
        Target = entry.Target,
        Outcome = entry.Outcome,
        BotName = entry.BotName,
        Actor = entry.Actor,
        OsUser = entry.OsUser,
        ChatRoomId = entry.ChatRoomId,
        RunId = entry.RunId,
        DeviceLabel = entry.DeviceLabel,
    };
}

internal sealed class AuditSaveInterceptor(AuditForwardingState state) : SaveChangesInterceptor
{
    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        state.Saving(eventData.Context);
        return result;
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        state.Saving(eventData.Context);
        return ValueTask.FromResult(result);
    }

    public override int SavedChanges(SaveChangesCompletedEventData eventData, int result)
    {
        state.Saved(eventData.Context);
        return result;
    }

    public override ValueTask<int> SavedChangesAsync(
        SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
    {
        state.Saved(eventData.Context);
        return ValueTask.FromResult(result);
    }

    public override void SaveChangesFailed(DbContextErrorEventData eventData) => state.SaveFailed();

    public override Task SaveChangesFailedAsync(DbContextErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        state.SaveFailed();
        return Task.CompletedTask;
    }
}

internal sealed class AuditTransactionInterceptor(AuditForwardingState state) : DbTransactionInterceptor
{
    public override InterceptionResult TransactionCommitting(
        DbTransaction transaction, TransactionEventData eventData, InterceptionResult result)
    {
        state.PrepareCommit(transaction, eventData.TransactionId);
        return result;
    }

    public override async ValueTask<InterceptionResult> TransactionCommittingAsync(
        DbTransaction transaction, TransactionEventData eventData, InterceptionResult result,
        CancellationToken cancellationToken = default)
    {
        await state.PrepareCommitAsync(transaction, eventData.TransactionId, cancellationToken);
        return result;
    }

    public override void RolledBackToSavepoint(DbTransaction transaction, TransactionEventData eventData) =>
        state.SavepointRolledBack(eventData.TransactionId);

    public override Task RolledBackToSavepointAsync(
        DbTransaction transaction, TransactionEventData eventData, CancellationToken cancellationToken = default)
    {
        state.SavepointRolledBack(eventData.TransactionId);
        return Task.CompletedTask;
    }

    public override void TransactionCommitted(DbTransaction transaction, TransactionEndEventData eventData) =>
        state.Committed(eventData.TransactionId);

    public override Task TransactionCommittedAsync(
        DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        state.Committed(eventData.TransactionId);
        return Task.CompletedTask;
    }

    public override void TransactionRolledBack(DbTransaction transaction, TransactionEndEventData eventData) =>
        state.RolledBack(eventData.TransactionId);

    public override Task TransactionRolledBackAsync(
        DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        state.RolledBack(eventData.TransactionId);
        return Task.CompletedTask;
    }
}
