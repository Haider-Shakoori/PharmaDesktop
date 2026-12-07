using BusinessOS.Pharmacy.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

namespace BusinessOS.Pharmacy.Persistence.Branches;

// The source resolves current authenticated inventory evidence together with the
// original local creation authorization. Request fields are lookup keys, not proof.
public interface IScopedBranchBatchImportSource
{
    Task<ScopedBranchBatchImport?> ReadVerifiedAsync(BranchStockMetadataGrant grant, string serverBatchId,
        CancellationToken ct);
}

public sealed record ScopedBranchBatchImport(
    BranchProductBatchMapping Mapping, BranchProductBatchEvidence Evidence,
    string LocalMedicineId, string BatchKey, string? BatchNumber,
    DateOnly? ManufacturedAt, DateOnly? ExpiresAt, string Status,
    decimal ReceivedQuantity, decimal AvailableQuantity, decimal PurchaseCost,
    decimal? SalePrice, DateTimeOffset ServerCreatedAt, DateTimeOffset ServerUpdatedAt);

public enum ScopedBranchBatchImportOutcome { Unavailable, AlreadyPresent, Imported, RequiresStockReconciliation }

// Opt-in scope only. A missing link is not permission to adopt an existing batch.
// Nonzero baselines additionally require explicit reconciliation opt-in and a quiescent database.
public sealed class ScopedBranchBatchImporter(
    IDbContextFactory<PharmacyDbContext> factory, BranchProductBatchLinkageLedger ledger,
    IScopedBranchBatchImportSource source, bool enabled = false, bool reconcileNewBalances = false)
{
    public async Task<ScopedBranchBatchImportOutcome> ImportInactiveBalanceAsync(
        BranchStockMetadataGrant grant, string serverBatchId, CancellationToken ct = default)
    {
        if (!enabled || !Ulid(serverBatchId))
            return ScopedBranchBatchImportOutcome.Unavailable;

        var origin = await source.ReadVerifiedAsync(grant, serverBatchId, ct).ConfigureAwait(false);
        if (origin is null) return ScopedBranchBatchImportOutcome.Unavailable;
        var link = origin.Mapping;
        var local = link.Local;
        if (link.ServerProductBatchId != serverBatchId || grant.DatabaseInstanceId == Guid.Empty ||
            grant.AuthorityGeneration == Guid.Empty || grant.DatabaseInstanceId != local.DatabaseInstanceId ||
            grant.Scope.TenantId != local.TenantId || grant.Scope.BranchId != local.BranchId ||
            !grant.Scope.IncludesLocation(local.StockLocationId) ||
            origin.Evidence.Kind is not (BranchProductBatchEvidenceKind.VerifiedOriginalLineage or BranchProductBatchEvidenceKind.AuditedExplicitReconciliation) ||
            local.LocalBatchId is not { Length: > 0 and <= 36 } || origin.LocalMedicineId is not { Length: > 0 and <= 36 } ||
            origin.BatchKey is not { Length: > 0 and <= 191 } || origin.BatchNumber?.Length > 120 ||
            origin.Status is not ("active" or "quarantined" or "recalled" or "damaged") ||
            origin.ServerCreatedAt.Offset != TimeSpan.Zero || origin.ServerUpdatedAt.Offset != TimeSpan.Zero ||
            origin.ServerCreatedAt == default || origin.ServerUpdatedAt < origin.ServerCreatedAt ||
            origin.ReceivedQuantity < 0 || origin.AvailableQuantity < 0 || origin.AvailableQuantity > origin.ReceivedQuantity ||
            origin.PurchaseCost < 0 || origin.SalePrice is < 0)
            throw new UnauthorizedAccessException("The exact scoped inventory creation evidence did not match.");

        if (!reconcileNewBalances && (origin.ReceivedQuantity != 0m || origin.AvailableQuantity != 0m))
            return ScopedBranchBatchImportOutcome.RequiresStockReconciliation;

        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var existing = await db.Set<ProductBatchEntity>().AsNoTracking().SingleOrDefaultAsync(
            row => EF.Functions.Collate(row.Id, "NOCASE") == local.LocalBatchId, ct).ConfigureAwait(false);
        if (existing is not null)
        {
            if (existing.Id != local.LocalBatchId || existing.MedicineId != origin.LocalMedicineId)
                return ScopedBranchBatchImportOutcome.RequiresStockReconciliation;
            var recorded = await ledger.ResolveAsync(grant, local, ct).ConfigureAwait(false);
            return recorded == link ? ScopedBranchBatchImportOutcome.AlreadyPresent : ScopedBranchBatchImportOutcome.RequiresStockReconciliation;
        }
        if (await db.Set<ProductBatchEntity>().AsNoTracking().AnyAsync(row =>
            row.MedicineId == origin.LocalMedicineId && row.StockLocationId == local.StockLocationId &&
            row.BatchKey == origin.BatchKey, ct).ConfigureAwait(false))
            return ScopedBranchBatchImportOutcome.RequiresStockReconciliation;
        if (!await db.Set<MedicineEntity>().AsNoTracking().AnyAsync(
            row => row.Id == origin.LocalMedicineId && row.IsActive, ct).ConfigureAwait(false))
            return ScopedBranchBatchImportOutcome.Unavailable;

        db.Add(new ProductBatchEntity
        {
            Id = local.LocalBatchId,
            MedicineId = origin.LocalMedicineId,
            BranchId = local.BranchId,
            StockLocationId = local.StockLocationId,
            BatchKey = origin.BatchKey,
            BatchNumber = origin.BatchNumber,
            ManufacturedAt = origin.ManufacturedAt,
            ExpiresAt = origin.ExpiresAt,
            Status = origin.Status,
            ReceivedQuantity = origin.ReceivedQuantity,
            AvailableQuantity = origin.AvailableQuantity,
            PurchaseCost = origin.PurchaseCost,
            SalePrice = origin.SalePrice,
            CreatedAt = origin.ServerCreatedAt,
            UpdatedAt = origin.ServerUpdatedAt,
        });
        try
        {
            await ledger.CommitNewTrackedBatchAsync(db, grant, link, origin.Evidence, ct).ConfigureAwait(false);
        }
        catch (ScopedBatchReconciliationPendingException)
        {
            return ScopedBranchBatchImportOutcome.RequiresStockReconciliation;
        }
        return ScopedBranchBatchImportOutcome.Imported;
    }

    private static bool Ulid(string value) => value is { Length: 26 } && value[0] is >= '0' and <= '7' &&
        (value == value.ToUpperInvariant() || value == value.ToLowerInvariant()) &&
        value.All(c => "0123456789ABCDEFGHJKMNPQRSTVWXYZ".Contains(char.ToUpperInvariant(c)));
}
