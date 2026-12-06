using BusinessOS.Pharmacy.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

namespace BusinessOS.Pharmacy.Persistence.Branches;

public enum BranchProductBatchEvidenceKind
{
    VerifiedOriginalLineage = 1,
    AuditedExplicitReconciliation = 2,
}

/// <summary>
/// Evidence identifiers only, not caller-declared proof. The verifier resolves these in trusted
/// records and independently checks the exact grant, local lineage/approval and backend inventory identity.
/// </summary>
public sealed record BranchProductBatchEvidence(
    BranchProductBatchEvidenceKind Kind, string BackendIdentityReference, string LocalAuditReference);

public interface IBranchProductBatchEvidenceVerifier
{
    // Must independently resolve both references; throw for missing, revoked, ambiguous or differently
    // scoped evidence. Equality of ID strings, medicine code or batch display attributes is not evidence.
    void DemandVerified(BranchStockMetadataGrant grant, BranchProductBatchMapping mapping, BranchProductBatchEvidence evidence);
}

/// <summary>
/// Disabled-by-default reconciler. Only inserts an exact immutable linkage reference in
/// an explicitly provisioned database; never modifies a batch, stock, outbox, or cursor.
/// </summary>
public sealed class BranchProductBatchLinkageLedger(
    IDbContextFactory<PharmacyDbContext> factory, IBranchStockMetadataAuthority authority,
    IBranchProductBatchEvidenceVerifier verifier, bool enabled = false)
{
    /// <returns>True for a new mapping; false for an exact already-recorded mapping.</returns>
    public async Task<bool> RecordAsync(BranchStockMetadataGrant grant, BranchProductBatchMapping mapping,
        BranchProductBatchEvidence evidence, CancellationToken ct = default)
    {
        var local = mapping.Local;
        if (!enabled || grant.DatabaseInstanceId == Guid.Empty || grant.AuthorityGeneration == Guid.Empty ||
            local.DatabaseInstanceId != grant.DatabaseInstanceId || local.TenantId != grant.Scope.TenantId ||
            local.BranchId != grant.Scope.BranchId || !grant.Scope.IncludesLocation(local.StockLocationId) ||
            !SafeReference(local.LocalBatchId, 36) || !SafeReference(evidence.LocalAuditReference, 128) ||
            !SafeReference(evidence.BackendIdentityReference, 128) ||
            mapping.ReconciliationReference != evidence.LocalAuditReference ||
            evidence.Kind is not (BranchProductBatchEvidenceKind.VerifiedOriginalLineage or BranchProductBatchEvidenceKind.AuditedExplicitReconciliation) ||
            !ValidUlid(mapping.ServerProductBatchId))
            throw Rejected();

        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await InventoryWriteTransaction.BeginAsync(db, ct);
        if (!await db.Set<LocalDatabaseIdentityEntity>().AsNoTracking().AnyAsync(row =>
                row.Id == 1 && row.TenantId == local.TenantId && row.DatabaseInstanceId == local.DatabaseInstanceId, ct) ||
            !await db.Set<BranchEntity>().AsNoTracking().AnyAsync(row => row.Id == local.BranchId && row.IsActive, ct) ||
            !await db.Set<StockLocationEntity>().AsNoTracking().AnyAsync(row =>
                row.Id == local.StockLocationId && row.BranchId == local.BranchId && row.IsActive, ct) ||
            !await db.Set<ProductBatchEntity>().AsNoTracking().AnyAsync(row =>
                row.Id == local.LocalBatchId && row.BranchId == local.BranchId && row.StockLocationId == local.StockLocationId, ct))
            throw Rejected();

        verifier.DemandVerified(grant, mapping, evidence);

        await using var command = tx.Connection!.CreateCommand();
        command.Transaction = tx;
        command.Parameters.AddWithValue("$tenant", local.TenantId);
        command.Parameters.AddWithValue("$db", local.DatabaseInstanceId.ToString("D"));
        command.Parameters.AddWithValue("$branch", local.BranchId);
        command.Parameters.AddWithValue("$location", local.StockLocationId);
        command.Parameters.AddWithValue("$local", local.LocalBatchId);
        command.Parameters.AddWithValue("$server", mapping.ServerProductBatchId);
        command.Parameters.AddWithValue("$audit", mapping.ReconciliationReference);
        command.CommandText = """
            SELECT tenant_id, branch_id, stock_location_id, local_batch_id, server_batch_ulid, audit_reference
            FROM branch_product_batch_linkage
            WHERE database_instance_id=$db AND (local_batch_id=$local COLLATE NOCASE OR server_batch_ulid=$server COLLATE NOCASE)
            """;
        bool exists;
        await using (var read = await command.ExecuteReaderAsync(ct))
        {
            exists = await read.ReadAsync(ct);
            if (exists && (read.GetString(0) != local.TenantId || read.GetString(1) != local.BranchId ||
                read.GetString(2) != local.StockLocationId || read.GetString(3) != local.LocalBatchId ||
                read.GetString(4) != mapping.ServerProductBatchId || read.GetString(5) != mapping.ReconciliationReference ||
                await read.ReadAsync(ct)))
                throw Rejected();
        }

        if (!exists)
        {
            command.CommandText = """
                INSERT INTO branch_product_batch_linkage
                    (tenant_id, database_instance_id, branch_id, stock_location_id, local_batch_id, server_batch_ulid, audit_reference)
                VALUES ($tenant, $db, $branch, $location, $local, $server, $audit)
                """;
            if (await command.ExecuteNonQueryAsync(ct) != 1) throw Rejected();
        }

        var committed = false;
        authority.CommitMetadata(grant, () =>
        {
            ct.ThrowIfCancellationRequested();
            InventoryWriteTransaction.Commit(db, tx, ct);
            committed = true;
        }, ct);
        if (!committed) throw Rejected();
        return !exists;
    }

    private static bool SafeReference(string id, int limit) =>
        id.Length > 0 && id.Length <= limit && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    private static bool ValidUlid(string id) => id.Length == 26 && id[0] is >= '0' and <= '7' &&
        (id == id.ToUpperInvariant() || id == id.ToLowerInvariant()) &&
        id.All(c => "0123456789ABCDEFGHJKMNPQRSTVWXYZ".Contains(char.ToUpperInvariant(c)));

    private static InvalidOperationException Rejected() =>
        new("The immutable product batch linkage is not authorized or conflicts with existing evidence.");
}
