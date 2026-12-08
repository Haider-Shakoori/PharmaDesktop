using System.Globalization;
using System.Text.Json;
using BusinessOS.Pharmacy.Application.Abstractions.Sync;
using BusinessOS.Pharmacy.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

namespace BusinessOS.Pharmacy.Persistence.Branches;

public enum ScopedBalanceOutcome
{
    Matched,
    PendingLocalWork,
    DifferenceRequiresReview,
}

public sealed record ScopedBalanceReview(string LocalBatchId, string ServerBatchId,
    decimal LocalReceived, decimal RemoteReceived, decimal LocalAvailable, decimal RemoteAvailable,
    ScopedBalanceOutcome Outcome);

/// <summary>Read-only reconciliation of an existing, independently verified batch link.
/// A matching ID, medicine code or lot number is never sufficient proof. No stock changes,
/// ledger postings, outbox acknowledgements or cursor advances are performed.</summary>
public sealed class ScopedBranchBalanceReconciliation(IDbContextFactory<PharmacyDbContext> factory,
    BranchProductBatchLinkageLedger links, IBranchStockMetadataAuthority authority)
{
    public async Task<ScopedBalanceReview> ReviewAsync(BranchStockMetadataGrant grant,
        LocalProductBatchReference local, CloudSyncRemoteRecord remote, CancellationToken ct = default)
    {
        if (grant.AuthorityGeneration == Guid.Empty || grant.Scope.AccessStamp != grant.AuthorityGeneration ||
            grant.DatabaseInstanceId == Guid.Empty || local.DatabaseInstanceId != grant.DatabaseInstanceId ||
            local.TenantId != grant.Scope.TenantId || local.BranchId != grant.Scope.BranchId ||
            !grant.Scope.IncludesLocation(local.StockLocationId))
            throw Denied();

        var link = await links.ResolveAsync(grant, local, ct) ?? throw Denied();
        var balance = ReadVerifiedBalance(link, remote);

        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (!await db.Set<LocalDatabaseIdentityEntity>().AsNoTracking().AnyAsync(x =>
                x.Id == 1 && x.TenantId == local.TenantId && x.DatabaseInstanceId == local.DatabaseInstanceId, ct))
            throw Denied();
        var batch = await db.Set<ProductBatchEntity>().AsNoTracking()
            .Where(x => x.Id == local.LocalBatchId && x.BranchId == local.BranchId &&
                x.StockLocationId == local.StockLocationId && x.StockLocation.IsActive && x.StockLocation.Branch.IsActive)
            .Select(x => new { x.ReceivedQuantity, x.AvailableQuantity }).SingleOrDefaultAsync(ct) ?? throw Denied();

        // Legacy pending events may have incomplete ownership or affect another
        // linked record indirectly. Conservatively block a reconciliation decision
        // while any operational event or staged adjustment remains unresolved.
        var pending = await db.Set<CloudSyncOutboxEntity>().AsNoTracking().AnyAsync(x => x.Status != "synced", ct);
        if (!pending)
        {
            await using var command = db.Database.GetDbConnection().CreateCommand();
            command.Transaction = Microsoft.EntityFrameworkCore.Storage.DbContextTransactionExtensions.GetDbTransaction(tx);
            command.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='branch_inventory_pending_adjustments'";
            if (await command.ExecuteScalarAsync(ct) is not null)
            {
                command.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='branch_inventory_adjustment_acceptances'";
                var hasAcceptances = await command.ExecuteScalarAsync(ct) is not null;
                command.CommandText = "SELECT 1 FROM branch_inventory_pending_adjustments p" +
                    (hasAcceptances ? " WHERE NOT EXISTS (SELECT 1 FROM branch_inventory_adjustment_acceptances a WHERE a.idempotency_key=p.idempotency_key)" : "") +
                    " LIMIT 1";
                pending = await command.ExecuteScalarAsync(ct) is not null;
            }
        }
        var outcome = Classify(batch.ReceivedQuantity, batch.AvailableQuantity, balance.Received, balance.Available, pending);
        await tx.RollbackAsync(ct);
        // Recheck the independent evidence after reading the snapshot. The
        // result is for review only, never a later authorization to mutate.
        if (await links.ResolveAsync(grant, local, ct) != link) throw Denied();
        var verified = false;
        authority.CommitMetadata(grant, () => { ct.ThrowIfCancellationRequested(); verified = true; }, ct);
        if (!verified) throw Denied();
        return new(local.LocalBatchId, link.ServerProductBatchId, batch.ReceivedQuantity,
            balance.Received, batch.AvailableQuantity, balance.Available, outcome);
    }

    public static ScopedBalanceOutcome Classify(decimal localReceived, decimal localAvailable,
        decimal remoteReceived, decimal remoteAvailable, bool pendingLocalWork)
    {
        if (localReceived < 0 || localAvailable < 0 || localAvailable > localReceived ||
            remoteReceived < 0 || remoteAvailable < 0 || remoteAvailable > remoteReceived)
            throw Denied();
        if (pendingLocalWork) return ScopedBalanceOutcome.PendingLocalWork;
        return localReceived == remoteReceived && localAvailable == remoteAvailable
            ? ScopedBalanceOutcome.Matched : ScopedBalanceOutcome.DifferenceRequiresReview;
    }

    private static (decimal Received, decimal Available) ReadVerifiedBalance(BranchProductBatchMapping link, CloudSyncRemoteRecord remote)
    {
        try
        {
            if (remote.PayloadJson is not { Length: > 0 and <= 8192 } || remote.ServerId != link.ServerProductBatchId)
                throw Denied();
            using var document = JsonDocument.Parse(remote.PayloadJson, new JsonDocumentOptions { MaxDepth = 8 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw Denied();
            var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var field in root.EnumerateObject())
                if (!fields.TryAdd(field.Name, field.Value)) throw Denied();
            string? Text(string key) => fields.TryGetValue(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            decimal Quantity(string key) => decimal.TryParse(Text(key), NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out var amount) && decimal.Round(amount, 4) == amount ? amount : throw Denied();
            if (Text("id") != link.ServerProductBatchId || Text("branch_id") != link.Local.BranchId ||
                Text("stock_location_id") != link.Local.StockLocationId ||
                !fields.TryGetValue("is_deleted", out var deleted) || deleted.ValueKind != JsonValueKind.False)
                throw Denied();
            return (Quantity("received_quantity"), Quantity("available_quantity"));
        }
        catch (JsonException) { throw Denied(); }
    }

    private static UnauthorizedAccessException Denied() => new("Exact current linked-batch reconciliation evidence is required.");
}
