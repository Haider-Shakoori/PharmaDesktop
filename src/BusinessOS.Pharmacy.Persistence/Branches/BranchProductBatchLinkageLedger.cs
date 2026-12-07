using BusinessOS.Pharmacy.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Data.Sqlite;
using System.Security.Cryptography;
using System.Text.Json;

namespace BusinessOS.Pharmacy.Persistence.Branches;

public sealed class ScopedBatchReconciliationPendingException : InvalidOperationException
{
    public ScopedBatchReconciliationPendingException() : base("Local work requires explicit stock reconciliation.") { }
}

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

// Scoped import adapters must verify the exact normalized batch contents against trusted server
// evidence and original local creation facts, not just the caller's IDs or claimed evidence type.
public interface IBranchProductBatchOriginVerifier : IBranchProductBatchEvidenceVerifier
{
    void DemandVerifiedOrigin(BranchStockMetadataGrant grant, BranchProductBatchMapping mapping,
        BranchProductBatchEvidence evidence, string batchContentSha256);
}

/// <summary>
/// Disabled-by-default reconciler. Only inserts an exact immutable linkage reference in
/// a verified database; never modifies a batch, stock, outbox, or cursor.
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

        var existed = await PersistLinkAsync(tx, mapping, evidence, ct);

        var committed = false;
        authority.CommitMetadata(grant, () =>
        {
            ct.ThrowIfCancellationRequested();
            if (committed) throw Rejected();
            verifier.DemandVerified(grant, mapping, evidence);
            InventoryWriteTransaction.Commit(db, tx, ct);
            committed = true;
        }, ct);
        if (!committed) throw Rejected();
        return !existed;
    }

    // For an authenticated scoped importer, not for the legacy natural-key materializer.
    // Local batch creation and its exact lineage either both commit or both roll back.
    public async Task CommitNewTrackedBatchAsync(PharmacyDbContext db, BranchStockMetadataGrant grant,
        BranchProductBatchMapping mapping, BranchProductBatchEvidence evidence, CancellationToken ct = default)
    {
        var local = mapping.Local;
        if (!enabled || verifier is not IBranchProductBatchOriginVerifier origin || db.Database.CurrentTransaction is not null ||
            grant.DatabaseInstanceId == Guid.Empty || grant.AuthorityGeneration == Guid.Empty ||
            local.DatabaseInstanceId != grant.DatabaseInstanceId || local.TenantId != grant.Scope.TenantId ||
            local.BranchId != grant.Scope.BranchId || !grant.Scope.IncludesLocation(local.StockLocationId) ||
            !SafeReference(local.LocalBatchId, 36) || !SafeReference(evidence.LocalAuditReference, 128) ||
            !SafeReference(evidence.BackendIdentityReference, 128) ||
            mapping.ReconciliationReference != evidence.LocalAuditReference ||
            evidence.Kind is not (BranchProductBatchEvidenceKind.VerifiedOriginalLineage or BranchProductBatchEvidenceKind.AuditedExplicitReconciliation) ||
            !ValidUlid(mapping.ServerProductBatchId))
            throw Rejected();

        var changed = db.ChangeTracker.Entries().Where(entry =>
            entry.State is EntityState.Added or EntityState.Modified or EntityState.Deleted).ToArray();
        if (changed.Length != 1 || changed[0].State != EntityState.Added ||
            changed[0].Entity is not ProductBatchEntity batch || batch.Id != local.LocalBatchId ||
            batch.BranchId != local.BranchId || batch.StockLocationId != local.StockLocationId ||
            batch.ReceivedQuantity < 0 || batch.AvailableQuantity < 0 || batch.AvailableQuantity > batch.ReceivedQuantity)
            throw Rejected();

        await using var tx = await InventoryWriteTransaction.BeginAsync(db, ct);
        if (!await db.Set<LocalDatabaseIdentityEntity>().AsNoTracking().AnyAsync(row =>
                row.Id == 1 && row.TenantId == local.TenantId && row.DatabaseInstanceId == local.DatabaseInstanceId, ct) ||
            !await db.Set<StockLocationEntity>().AsNoTracking().AnyAsync(row =>
                row.Id == local.StockLocationId && row.BranchId == local.BranchId && row.IsActive && row.Branch.IsActive, ct) ||
            !await db.Set<MedicineEntity>().AsNoTracking().AnyAsync(
                row => row.Id == batch.MedicineId && row.IsActive, ct) ||
            await db.Set<ProductBatchEntity>().AsNoTracking().AnyAsync(row =>
                EF.Functions.Collate(row.Id, "NOCASE") == local.LocalBatchId ||
                (row.MedicineId == batch.MedicineId && row.StockLocationId == batch.StockLocationId &&
                 row.BatchKey == batch.BatchKey), ct))
            throw Rejected();

        if (batch.ReceivedQuantity != 0m || batch.AvailableQuantity != 0m)
        {
            // Legacy pending payloads may lack trustworthy ownership. Do not guess which
            // medicine/batch they affect. Block the baseline while any unresolved work exists.
            if (await db.Set<CloudSyncOutboxEntity>().AsNoTracking().AnyAsync(
                    row => row.Status != "synced", ct))
                throw new ScopedBatchReconciliationPendingException();
            using var pending = tx.Connection!.CreateCommand();
            pending.Transaction = tx;
            pending.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='branch_inventory_pending_adjustments'";
            if (await pending.ExecuteScalarAsync(ct) is not null)
            {
                pending.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='branch_inventory_adjustment_acceptances'";
                var hasAcceptances = await pending.ExecuteScalarAsync(ct) is not null;
                pending.CommandText = "SELECT 1 FROM branch_inventory_pending_adjustments p" +
                    (hasAcceptances ? " WHERE NOT EXISTS (SELECT 1 FROM branch_inventory_adjustment_acceptances a WHERE a.idempotency_key=p.idempotency_key)" : "") +
                    " LIMIT 1";
                if (await pending.ExecuteScalarAsync(ct) is not null)
                    throw new ScopedBatchReconciliationPendingException();
            }
        }

        var digest = BatchContentDigest(batch);
        origin.DemandVerifiedOrigin(grant, mapping, evidence, digest);
        // Existing linkage for a not-yet-materialized batch is inconsistent. Never adopt it.
        if (await PersistLinkAsync(tx, mapping, evidence, ct)) throw Rejected();
        // A remote baseline is evidence, not a locally generated stock movement. Preserve
        // its exact quantities and origin atomically without enqueuing a duplicate receipt.
        using (var baseline = tx.Connection!.CreateCommand())
        {
            baseline.Transaction = tx;
            baseline.CommandText = """
                CREATE TABLE IF NOT EXISTS branch_batch_import_baselines (
                    database_instance_id TEXT NOT NULL, local_batch_id TEXT NOT NULL,
                    server_batch_id TEXT NOT NULL, audit_reference TEXT NOT NULL,
                    actor_id TEXT NOT NULL, scope_revision TEXT NOT NULL, content_sha256 TEXT NOT NULL,
                    received_quantity TEXT NOT NULL, available_quantity TEXT NOT NULL,
                    PRIMARY KEY(database_instance_id,local_batch_id));
                INSERT INTO branch_batch_import_baselines VALUES
                    ($db,$local,$server,$audit,$actor,$revision,$digest,$received,$available);
                """;
            baseline.Parameters.AddWithValue("$db", local.DatabaseInstanceId.ToString("D"));
            baseline.Parameters.AddWithValue("$local", local.LocalBatchId);
            baseline.Parameters.AddWithValue("$server", mapping.ServerProductBatchId);
            baseline.Parameters.AddWithValue("$audit", evidence.LocalAuditReference);
            baseline.Parameters.AddWithValue("$actor", grant.Scope.UserId);
            baseline.Parameters.AddWithValue("$revision", grant.Scope.Revision);
            baseline.Parameters.AddWithValue("$digest", digest);
            baseline.Parameters.AddWithValue("$received", batch.ReceivedQuantity.ToString(System.Globalization.CultureInfo.InvariantCulture));
            baseline.Parameters.AddWithValue("$available", batch.AvailableQuantity.ToString(System.Globalization.CultureInfo.InvariantCulture));
            await baseline.ExecuteNonQueryAsync(ct);
        }
        if (await db.SaveChangesAsync(acceptAllChangesOnSuccess: false, cancellationToken: ct) != 1)
            throw Rejected();

        var committed = false;
        authority.CommitMetadata(grant, () =>
        {
            ct.ThrowIfCancellationRequested();
            if (committed) throw Rejected();
            if (BatchContentDigest(batch) != digest) throw Rejected();
            origin.DemandVerifiedOrigin(grant, mapping, evidence, digest);
            InventoryWriteTransaction.Commit(db, tx, ct);
            committed = true;
        }, ct);
        if (!committed) throw Rejected();
        db.ChangeTracker.AcceptAllChanges();
    }

    // Review material only. The server administrator must explicitly approve these
    // exact bytes; producing them grants no permission and records no linkage.
    public static string DescribeImport(ScopedBranchBatchImport origin) => BatchContentJson(new ProductBatchEntity
    {
        Id = origin.Mapping.Local.LocalBatchId, MedicineId = origin.LocalMedicineId,
        BranchId = origin.Mapping.Local.BranchId, StockLocationId = origin.Mapping.Local.StockLocationId,
        BatchKey = origin.BatchKey, BatchNumber = origin.BatchNumber, ManufacturedAt = origin.ManufacturedAt,
        ExpiresAt = origin.ExpiresAt, Status = origin.Status, ReceivedQuantity = origin.ReceivedQuantity,
        AvailableQuantity = origin.AvailableQuantity, PurchaseCost = origin.PurchaseCost, SalePrice = origin.SalePrice,
        CreatedAt = origin.ServerCreatedAt, UpdatedAt = origin.ServerUpdatedAt,
    });

    private static decimal Normalize(decimal value) => decimal.Parse(
        value.ToString("0.############################", System.Globalization.CultureInfo.InvariantCulture),
        System.Globalization.CultureInfo.InvariantCulture);

    private static string BatchContentDigest(ProductBatchEntity batch) =>
        Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(BatchContentJson(batch))));

    private static string BatchContentJson(ProductBatchEntity batch) => JsonSerializer.Serialize(new
        {
            batch.Id, batch.MedicineId, batch.SupplierId, batch.PurchaseOrderId, batch.GoodsReceiptId,
            batch.BranchId, batch.StockLocationId, batch.BatchNumber, batch.BatchKey, batch.ManufacturedAt,
            batch.ExpiresAt, batch.Status, ReceivedQuantity = Normalize(batch.ReceivedQuantity),
            AvailableQuantity = Normalize(batch.AvailableQuantity), PurchaseCost = Normalize(batch.PurchaseCost),
            SalePrice = batch.SalePrice is { } price ? (decimal?)Normalize(price) : null,
            batch.LastMovementAt, batch.CreatedAt, batch.UpdatedAt,
        });

    private static async Task<bool> PersistLinkAsync(SqliteTransaction tx, BranchProductBatchMapping mapping,
        BranchProductBatchEvidence evidence, CancellationToken ct)
    {
        var local = mapping.Local;
        await using (var provision = tx.Connection!.CreateCommand())
        {
            provision.Transaction = tx;
            provision.CommandText = Schema;
            await provision.ExecuteNonQueryAsync(ct);
        }

        await using var command = tx.Connection!.CreateCommand();
        command.Transaction = tx;
        command.Parameters.AddWithValue("$tenant", local.TenantId);
        command.Parameters.AddWithValue("$db", local.DatabaseInstanceId.ToString("D"));
        command.Parameters.AddWithValue("$branch", local.BranchId);
        command.Parameters.AddWithValue("$location", local.StockLocationId);
        command.Parameters.AddWithValue("$local", local.LocalBatchId);
        command.Parameters.AddWithValue("$server", mapping.ServerProductBatchId);
        command.Parameters.AddWithValue("$audit", mapping.ReconciliationReference);
        command.Parameters.AddWithValue("$backend", evidence.BackendIdentityReference);
        command.Parameters.AddWithValue("$kind", (int)evidence.Kind);
        command.CommandText = """
            SELECT tenant_id, branch_id, stock_location_id, local_batch_id, server_batch_ulid, audit_reference,
                backend_reference, evidence_kind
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
                read.GetString(6) != evidence.BackendIdentityReference || read.GetInt32(7) != (int)evidence.Kind ||
                await read.ReadAsync(ct)))
                throw Rejected();
        }

        if (!exists)
        {
            command.CommandText = """
                INSERT INTO branch_product_batch_linkage
                    (tenant_id, database_instance_id, branch_id, stock_location_id, local_batch_id,
                     server_batch_ulid, audit_reference, backend_reference, evidence_kind)
                VALUES ($tenant, $db, $branch, $location, $local, $server, $audit, $backend, $kind)
                """;
            if (await command.ExecuteNonQueryAsync(ct) != 1) throw Rejected();
        }

        return exists;
    }

    // Recheck proof and live authority before using the stored link. A database row is not authority.
    public async Task<BranchProductBatchMapping?> ResolveAsync(
        BranchStockMetadataGrant grant, LocalProductBatchReference local, CancellationToken ct = default)
    {
        if (!enabled || grant.DatabaseInstanceId == Guid.Empty || grant.AuthorityGeneration == Guid.Empty ||
            local.DatabaseInstanceId != grant.DatabaseInstanceId || local.TenantId != grant.Scope.TenantId ||
            local.BranchId != grant.Scope.BranchId || !grant.Scope.IncludesLocation(local.StockLocationId) ||
            !SafeReference(local.LocalBatchId, 36))
            throw Rejected();

        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await InventoryWriteTransaction.BeginAsync(db, ct);
        if (!await db.Set<LocalDatabaseIdentityEntity>().AsNoTracking().AnyAsync(row =>
                row.Id == 1 && row.TenantId == local.TenantId && row.DatabaseInstanceId == local.DatabaseInstanceId, ct) ||
            !await db.Set<ProductBatchEntity>().AsNoTracking().AnyAsync(row =>
                row.Id == local.LocalBatchId && row.BranchId == local.BranchId && row.StockLocationId == local.StockLocationId, ct) ||
            !await db.Set<StockLocationEntity>().AsNoTracking().AnyAsync(row =>
                row.Id == local.StockLocationId && row.BranchId == local.BranchId && row.IsActive && row.Branch.IsActive, ct))
            throw Rejected();

        using var query = tx.Connection!.CreateCommand();
        query.Transaction = tx;
        query.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='branch_product_batch_linkage'";
        BranchProductBatchMapping? mapping = null;
        BranchProductBatchEvidence? evidence = null;
        if (await query.ExecuteScalarAsync(ct) is not null)
        {
            query.Parameters.AddWithValue("$instance", local.DatabaseInstanceId.ToString("D"));
            query.Parameters.AddWithValue("$local", local.LocalBatchId);
            query.CommandText = """
                SELECT tenant_id, branch_id, stock_location_id, local_batch_id, server_batch_ulid,
                    audit_reference, backend_reference, evidence_kind
                FROM branch_product_batch_linkage
                WHERE database_instance_id=$instance AND local_batch_id=$local COLLATE NOCASE
                """;
            await using (var row = await query.ExecuteReaderAsync(ct))
            {
                if (await row.ReadAsync(ct))
                {
                    var server = row.GetString(4);
                    var audit = row.GetString(5);
                    var backend = row.GetString(6);
                    var kind = (BranchProductBatchEvidenceKind)row.GetInt32(7);
                    if (row.GetString(0) != local.TenantId || row.GetString(1) != local.BranchId ||
                        row.GetString(2) != local.StockLocationId || row.GetString(3) != local.LocalBatchId ||
                        !ValidUlid(server) || !SafeReference(audit, 128) || !SafeReference(backend, 128) ||
                        kind is not (BranchProductBatchEvidenceKind.VerifiedOriginalLineage or BranchProductBatchEvidenceKind.AuditedExplicitReconciliation) ||
                        await row.ReadAsync(ct))
                        throw Rejected();
                    mapping = new(local, server, audit);
                    evidence = new(kind, backend, audit);
                }
            }
            if (mapping is not null)
            {
                query.Parameters.AddWithValue("$server", mapping.ServerProductBatchId);
                query.CommandText = """
                    SELECT COUNT(*) FROM branch_product_batch_linkage
                    WHERE database_instance_id=$instance AND server_batch_ulid=$server COLLATE NOCASE
                    """;
                if (Convert.ToInt64(await query.ExecuteScalarAsync(ct)) != 1) throw Rejected();
            }
        }

        var committed = false;
        authority.CommitMetadata(grant, () =>
        {
            ct.ThrowIfCancellationRequested();
            if (committed) throw Rejected();
            if (mapping is not null) verifier.DemandVerified(grant, mapping, evidence ?? throw Rejected());
            InventoryWriteTransaction.Commit(db, tx, ct);
            committed = true;
        }, ct);
        return committed ? mapping : throw Rejected();
    }

    private const string Schema = """
        CREATE TABLE IF NOT EXISTS branch_product_batch_linkage (
            tenant_id TEXT NOT NULL, database_instance_id TEXT NOT NULL, branch_id TEXT NOT NULL,
            stock_location_id TEXT NOT NULL, local_batch_id TEXT COLLATE NOCASE NOT NULL,
            server_batch_ulid TEXT COLLATE NOCASE NOT NULL, audit_reference TEXT NOT NULL,
            backend_reference TEXT NOT NULL, evidence_kind INTEGER NOT NULL CHECK (evidence_kind IN (1,2)),
            PRIMARY KEY (database_instance_id, local_batch_id),
            UNIQUE (database_instance_id, server_batch_ulid)
        );
        """;

    private static bool SafeReference(string id, int limit) =>
        id.Length > 0 && id.Length <= limit && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    private static bool ValidUlid(string id) => id.Length == 26 && id[0] is >= '0' and <= '7' &&
        (id == id.ToUpperInvariant() || id == id.ToLowerInvariant()) &&
        id.All(c => "0123456789ABCDEFGHJKMNPQRSTVWXYZ".Contains(char.ToUpperInvariant(c)));

    private static InvalidOperationException Rejected() =>
        new("The immutable product batch linkage is not authorized or conflicts with existing evidence.");
}
