using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace BusinessOS.Pharmacy.Persistence;

internal static class InventoryWriteTransaction
{
    public static async Task<SqliteTransaction> BeginAsync(
        PharmacyDbContext context,
        CancellationToken cancellationToken)
    {
        context.StandaloneWriteGuard?.DemandWrite();
        var connection = (SqliteConnection)context.Database.GetDbConnection();

        if (connection.State != System.Data.ConnectionState.Open)
        {
            await connection.OpenAsync(cancellationToken);
        }

        var transaction = connection.BeginTransaction(deferred: false);
        await context.Database.UseTransactionAsync(transaction, cancellationToken);
        return transaction;
    }

    public static Task CommitAsync(PharmacyDbContext context, SqliteTransaction transaction, CancellationToken ct)
    {
        var guard = context.StandaloneWriteGuard;
        if (guard is null) return transaction.CommitAsync(ct);
        guard.Commit(transaction.Commit, ct);
        return Task.CompletedTask;
    }

    public static void Commit(PharmacyDbContext context, SqliteTransaction transaction, CancellationToken ct)
    {
        var guard = context.StandaloneWriteGuard;
        if (guard is null) { ct.ThrowIfCancellationRequested(); transaction.Commit(); }
        else guard.Commit(transaction.Commit, ct);
    }
}
