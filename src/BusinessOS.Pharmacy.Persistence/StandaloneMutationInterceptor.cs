using System.Data.Common;
using BusinessOS.Pharmacy.Application.Abstractions.Licensing;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore;
using BusinessOS.Pharmacy.Persistence.Entities;

namespace BusinessOS.Pharmacy.Persistence;

/// <summary>
/// All generated non-read SQL (including bulk updates, deletes and INSERT
/// RETURNING readers) must pass the runtime fence. Only ordinary SELECT
/// commands are allowed in archive mode. Explicit raw transactions also use
/// the guarded commit helper; the legacy host has no such interceptor.
/// </summary>
internal sealed class StandaloneMutationInterceptor(Func<IStandaloneWriteGuard> resolve) : DbCommandInterceptor
{
    public IStandaloneWriteGuard Guard => resolve();

    private void Require(DbCommand command)
    {
        var text = command.CommandText.TrimStart();
        // EF's ordinary read queries are SELECT. Unknown forms fail closed
        // rather than guessing whether a CTE/pragma can mutate data.
        if (!text.StartsWith("SELECT ", StringComparison.OrdinalIgnoreCase) &&
            !text.StartsWith("SELECT\n", StringComparison.OrdinalIgnoreCase))
            Guard.DemandWrite();
    }

    public override InterceptionResult<int> NonQueryExecuting(DbCommand command, CommandEventData data, InterceptionResult<int> result)
    { Require(command); return result; }
    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData data,
        InterceptionResult<int> result, CancellationToken cancellationToken = default)
    { cancellationToken.ThrowIfCancellationRequested(); Require(command); return ValueTask.FromResult(result); }
    public override InterceptionResult<object> ScalarExecuting(DbCommand command, CommandEventData data, InterceptionResult<object> result)
    { Require(command); return result; }
    public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(DbCommand command, CommandEventData data,
        InterceptionResult<object> result, CancellationToken cancellationToken = default)
    { cancellationToken.ThrowIfCancellationRequested(); Require(command); return ValueTask.FromResult(result); }
    public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData data, InterceptionResult<DbDataReader> result)
    { Require(command); return result; }
    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData data,
        InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    { cancellationToken.ThrowIfCancellationRequested(); Require(command); return ValueTask.FromResult(result); }
}

internal sealed class StandaloneSaveFence(Func<IStandaloneWriteGuard> resolve) : SaveChangesInterceptor
{
    private static int Additions<T>(DbContext context, Func<T, bool> current)
        where T : class
    {
        return context.ChangeTracker.Entries<T>().Count(e =>
            (e.State == EntityState.Added && current(e.Entity)) ||
            (e.State == EntityState.Modified && current(e.Entity) && !(bool)e.OriginalValues["IsActive"]!));
    }

    private void Prepare(DbContext? context)
    {
        if (context is null || !context.ChangeTracker.HasChanges()) return;
        var guard = resolve();
        guard.DemandWrite();
        context.Database.AutoTransactionBehavior = AutoTransactionBehavior.Always;

        // Active-state increases must occur within the immediate SQLite
        // transaction, not a deferred count followed by an unrelated save.
        var branches = Additions<BranchEntity>(context, x => x.IsActive);
        var terminals = Additions<RegisteredTerminalEntity>(context, x => x.IsActive);
        if (branches == 0 && terminals == 0) return;
        if (context.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Licensed capacity increases require a serialized database transaction.");
        if (branches > 0 && (long)context.Set<BranchEntity>().AsNoTracking().Count(x => x.IsActive) + branches > guard.BranchLimit)
            throw new InvalidOperationException("The signed branch allocation is exhausted.");
        if (terminals > 0 && (long)context.Set<RegisteredTerminalEntity>().AsNoTracking().Count(x => x.IsActive) + terminals > guard.LanTerminalLimit)
            throw new InvalidOperationException("The signed LAN terminal allocation is exhausted.");
    }

    public override InterceptionResult<int> SavingChanges(DbContextEventData data, InterceptionResult<int> result)
    { Prepare(data.Context); return result; }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData data,
        InterceptionResult<int> result, CancellationToken cancellationToken = default)
    { cancellationToken.ThrowIfCancellationRequested(); Prepare(data.Context); return ValueTask.FromResult(result); }
}

internal sealed class StandaloneTransactionInterceptor(Func<IStandaloneWriteGuard> resolve) : DbTransactionInterceptor
{
    public override InterceptionResult TransactionCommitting(DbTransaction transaction, TransactionEventData data, InterceptionResult result)
    { if (!result.IsSuppressed) resolve().Commit(transaction.Commit); return InterceptionResult.Suppress(); }

    public override ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction, TransactionEventData data,
        InterceptionResult result, CancellationToken cancellationToken = default)
    { if (!result.IsSuppressed) resolve().Commit(transaction.Commit, cancellationToken); return ValueTask.FromResult(InterceptionResult.Suppress()); }
}
