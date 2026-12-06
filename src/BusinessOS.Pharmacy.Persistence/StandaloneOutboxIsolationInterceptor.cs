using BusinessOS.Pharmacy.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace BusinessOS.Pharmacy.Persistence;

/// <summary>
/// At the actual EF write boundary, suppress new operational outbox events
/// only for a standalone host. Never erase or requeue pre-existing events.
/// Local sales, medicines, inventory and accounting entries remain intact.
/// </summary>
internal sealed class StandaloneOutboxIsolationInterceptor : SaveChangesInterceptor
{
    private static void Isolate(DbContext? context)
    {
        if (context is null) return;
        var outbox = context.ChangeTracker.Entries<CloudSyncOutboxEntity>().ToArray();
        if (outbox.Any(x => x.State is EntityState.Modified or EntityState.Deleted) ||
            context.ChangeTracker.Entries<CloudSyncCursorEntity>().Any(x => x.State is EntityState.Added or EntityState.Modified or EntityState.Deleted) ||
            context.ChangeTracker.Entries<CloudSyncRemoteRecordEntity>().Any(x => x.State is EntityState.Added or EntityState.Modified or EntityState.Deleted))
            throw new InvalidOperationException("Cloud replication state is frozen in standalone mode.");
        foreach (var item in outbox.Where(x => x.State == EntityState.Added))
            item.State = EntityState.Detached;
    }

    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        Isolate(eventData.Context);
        return result;
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
        InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Isolate(eventData.Context);
        return ValueTask.FromResult(result);
    }
}
