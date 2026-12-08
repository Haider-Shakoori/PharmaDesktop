using System.Security.Cryptography;
using System.Text;
using BusinessOS.Pharmacy.Application.Abstractions.Branches;
using BusinessOS.Pharmacy.Persistence.Entities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace BusinessOS.Pharmacy.Persistence;

public sealed record BranchInventoryPendingAdjustment(
    string TenantId, Guid DatabaseInstanceId, string UserId, string BranchId, string StockLocationId,
    string IdempotencyKey, string Payload, string PayloadSha256, Guid AccessStamp)
{
    // Original local identifiers in Payload are reconciliation hints, not server authority.
    public bool RequiresExactServerBatchMapping => true;
}

public sealed record BranchInventoryPendingAcceptance(
    string TenantId, Guid DatabaseInstanceId, string UserId, string BranchId, string StockLocationId,
    string IdempotencyKey, string OriginalPayloadSha256, string ServerBatchId, string AcceptanceId);

// No default implementation: must authenticate the exact accepted response and its mapped server batch,
// not parse an untrusted JSON flag or infer a mapping from local medicine code/batch number.
public interface IBranchInventoryPendingAcceptanceVerifier
{
    BranchInventoryPendingAcceptance VerifyAccepted(string evidence);
}

public enum BranchInventoryPendingAckResult { Acknowledged, AlreadyAcknowledged }

// Connected-only opt-in. Never registered in the legacy uploader or desktop startup.
public sealed class BranchInventoryPendingAdjustments(
    IDbContextFactory<PharmacyDbContext> factory,
    IBranchInventoryWriteAuthority authority,
    IBranchInventoryPendingAcceptanceVerifier receipts)
{
    private const BranchInventoryWriteOperation Operation = BranchInventoryWriteOperation.Adjustment;

    public async Task<IReadOnlyList<BranchInventoryPendingAdjustment>> ReadAsync(
        string locationId, int limit, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(locationId);
        if (limit is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(limit));
        var scope = Capture(locationId);
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await InventoryWriteTransaction.BeginAsync(db, ct);
        await DemandLocalAsync(db, scope, locationId, ct);
        var rows = new List<BranchInventoryPendingAdjustment>();
        if (TableExists(tx, "branch_inventory_pending_adjustments"))
        {
            var filter = TableExists(tx, "branch_inventory_adjustment_acceptances")
                ? " AND NOT EXISTS (SELECT 1 FROM branch_inventory_adjustment_acceptances a WHERE a.idempotency_key = p.idempotency_key)"
                : "";
            using var cmd = Command(tx, """
                SELECT p.idempotency_key, p.payload FROM branch_inventory_pending_adjustments p
                WHERE p.tenant_id = $tenant AND p.branch_id = $branch AND p.user_id = $user
                  AND p.stock_location_id = $location
                """ + filter + " ORDER BY p.idempotency_key LIMIT $limit");
            BindScope(cmd, scope, locationId);
            cmd.Parameters.AddWithValue("$limit", limit);
            using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var payload = reader.GetString(1);
                rows.Add(new(scope.Branch.TenantId, scope.Branch.DatabaseInstanceId, scope.UserId,
                    scope.Branch.BranchId, locationId, reader.GetString(0), payload, Digest(payload),
                    scope.Branch.AccessStamp));
            }
        }
        Fence(scope, locationId, () => InventoryWriteTransaction.Commit(db, tx, ct), ct);
        return rows.AsReadOnly();
    }

    // Opaque storage read only. The caller must independently unprotect and authenticate
    // the original staging binding and grant before treating these bytes as authority.
    public async Task<byte[]?> ReadProtectedStagingEvidenceAsync(
        BranchInventoryPendingAdjustment captured, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(captured);
        var scope = Capture(captured.StockLocationId);
        if (captured.TenantId != scope.Branch.TenantId || captured.DatabaseInstanceId != scope.Branch.DatabaseInstanceId ||
            captured.UserId != scope.UserId || captured.BranchId != scope.Branch.BranchId ||
            captured.AccessStamp != scope.Branch.AccessStamp || captured.Payload is not { Length: > 0 and <= 8192 } ||
            Digest(captured.Payload) != captured.PayloadSha256)
            throw Denied();

        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await InventoryWriteTransaction.BeginAsync(db, ct);
        await DemandLocalAsync(db, scope, captured.StockLocationId, ct);

        byte[]? envelope = null;
        if (TableExists(tx, "branch_inventory_pending_adjustments") &&
            TableExists(tx, "branch_inventory_adjustment_staging_evidence"))
        {
            using var read = Command(tx, """
                SELECT e.protected_evidence
                  FROM branch_inventory_pending_adjustments p
                  JOIN branch_inventory_adjustment_staging_evidence e ON e.idempotency_key = p.idempotency_key
                 WHERE p.idempotency_key = $key AND p.tenant_id = $tenant AND p.branch_id = $branch
                   AND p.stock_location_id = $location AND p.user_id = $user AND p.payload = $payload
                   AND e.original_payload_sha256 = $digest
                   AND typeof(e.protected_evidence) = 'blob' AND length(e.protected_evidence) BETWEEN 1 AND 65536;
                """);
            BindScope(read, scope, captured.StockLocationId);
            read.Parameters.AddWithValue("$key", captured.IdempotencyKey);
            read.Parameters.AddWithValue("$payload", captured.Payload);
            read.Parameters.AddWithValue("$digest", captured.PayloadSha256);
            envelope = await read.ExecuteScalarAsync(ct) as byte[];
        }
        Fence(scope, captured.StockLocationId, () => InventoryWriteTransaction.Commit(db, tx, ct), ct);
        return envelope;
    }

    public async Task<BranchInventoryPendingAckResult> AcknowledgeAsync(
        BranchInventoryPendingAdjustment captured, string evidence, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(captured);
        ArgumentException.ThrowIfNullOrWhiteSpace(evidence);
        var scope = Capture(captured.StockLocationId);
        if (captured.TenantId != scope.Branch.TenantId || captured.DatabaseInstanceId != scope.Branch.DatabaseInstanceId ||
            captured.UserId != scope.UserId || captured.BranchId != scope.Branch.BranchId ||
            captured.AccessStamp != scope.Branch.AccessStamp || Digest(captured.Payload) != captured.PayloadSha256)
            throw Denied();
        var accepted = receipts.VerifyAccepted(evidence);
        if (accepted is null || accepted.TenantId != captured.TenantId ||
            accepted.DatabaseInstanceId != captured.DatabaseInstanceId || accepted.UserId != captured.UserId ||
            accepted.BranchId != captured.BranchId || accepted.StockLocationId != captured.StockLocationId ||
            accepted.IdempotencyKey != captured.IdempotencyKey ||
            accepted.OriginalPayloadSha256 != captured.PayloadSha256 ||
            string.IsNullOrWhiteSpace(accepted.ServerBatchId) || string.IsNullOrWhiteSpace(accepted.AcceptanceId))
            throw Denied();

        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await InventoryWriteTransaction.BeginAsync(db, ct);
        await DemandLocalAsync(db, scope, captured.StockLocationId, ct);
        if (!TableExists(tx, "branch_inventory_pending_adjustments"))
            throw Denied();
        using (var pending = Command(tx, """
            SELECT payload FROM branch_inventory_pending_adjustments WHERE idempotency_key = $key
                AND tenant_id = $tenant AND branch_id = $branch AND user_id = $user AND stock_location_id = $location
            """))
        {
            BindScope(pending, scope, captured.StockLocationId);
            pending.Parameters.AddWithValue("$key", captured.IdempotencyKey);
            if (await pending.ExecuteScalarAsync(ct) is not string original ||
                original != captured.Payload || Digest(original) != captured.PayloadSha256)
                throw Denied();
        }

        var outcome = BranchInventoryPendingAckResult.Acknowledged;
        using (var create = Command(tx, """
            CREATE TABLE IF NOT EXISTS branch_inventory_adjustment_acceptances (
                idempotency_key TEXT PRIMARY KEY NOT NULL,
                acceptance_id TEXT NOT NULL UNIQUE,
                tenant_id TEXT NOT NULL,
                database_instance_id TEXT NOT NULL,
                branch_id TEXT NOT NULL,
                stock_location_id TEXT NOT NULL,
                user_id TEXT NOT NULL,
                payload_sha256 TEXT NOT NULL,
                server_batch_id TEXT NOT NULL,
                evidence_sha256 TEXT NOT NULL
            );
            """))
            await create.ExecuteNonQueryAsync(ct);

        using (var insert = Command(tx, """
            INSERT INTO branch_inventory_adjustment_acceptances
                (idempotency_key, acceptance_id, tenant_id, database_instance_id, branch_id, stock_location_id,
                 user_id, payload_sha256, server_batch_id, evidence_sha256)
            VALUES ($key, $accepted, $tenant, $database, $branch, $location, $user, $digest, $batch, $evidence)
            ON CONFLICT(idempotency_key) DO NOTHING;
            """))
        {
            BindReceipt(insert, scope, captured, accepted);
            insert.Parameters.AddWithValue("$evidence", Digest(evidence));
            if (await insert.ExecuteNonQueryAsync(ct) == 0)
            {
                // The verifier has authenticated the current proof. Expiry can be refreshed
                // without changing the accepted operation; keep the first evidence hash.
                using var replay = Command(tx, """
                    SELECT 1 FROM branch_inventory_adjustment_acceptances WHERE idempotency_key = $key
                       AND acceptance_id = $accepted AND tenant_id = $tenant AND database_instance_id = $database
                       AND branch_id = $branch AND stock_location_id = $location AND user_id = $user
                       AND payload_sha256 = $digest AND server_batch_id = $batch;
                    """);
                BindReceipt(replay, scope, captured, accepted);
                if (await replay.ExecuteScalarAsync(ct) is null) throw Denied();
                outcome = BranchInventoryPendingAckResult.AlreadyAcknowledged;
            }
        }
        Fence(scope, captured.StockLocationId, () => InventoryWriteTransaction.Commit(db, tx, ct), ct);
        return outcome;
    }

    private BranchInventoryWriteScope Capture(string location)
    {
        var current = authority.DemandCurrent(Operation);
        var s = current.Branch;
        if (string.IsNullOrWhiteSpace(current.UserId) || string.IsNullOrWhiteSpace(s.TenantId) ||
            string.IsNullOrWhiteSpace(s.BranchId) || s.DatabaseInstanceId == Guid.Empty ||
            s.AccessStamp == Guid.Empty || !s.AllowedLocationIds.Contains(location, StringComparer.Ordinal))
            throw Denied();
        return current with
        {
            Branch = s with { AllowedLocationIds = s.AllowedLocationIds.ToHashSet(StringComparer.Ordinal) }
        };
    }

    private void Fence(BranchInventoryWriteScope expected, string location, Action commit, CancellationToken ct)
    {
        var committed = false;
        authority.Commit(Operation, expected, () =>
        {
            if (committed) throw Denied();
            var current = Capture(location);
            if (expected.UserId != current.UserId || expected.Branch.TenantId != current.Branch.TenantId ||
                expected.Branch.DatabaseInstanceId != current.Branch.DatabaseInstanceId ||
                expected.Branch.BranchId != current.Branch.BranchId || expected.Branch.AccessStamp != current.Branch.AccessStamp ||
                !expected.Branch.AllowedLocationIds.SetEquals(current.Branch.AllowedLocationIds))
                throw Denied();
            commit();
            committed = true;
        }, ct);
        if (!committed) throw Denied();
    }

    private static async Task DemandLocalAsync(
        PharmacyDbContext db, BranchInventoryWriteScope s, string location, CancellationToken ct)
    {
        if (!await db.Set<LocalDatabaseIdentityEntity>().AsNoTracking().AnyAsync(
                x => x.Id == 1 && x.TenantId == s.Branch.TenantId && x.DatabaseInstanceId == s.Branch.DatabaseInstanceId, ct) ||
            !await db.Set<StockLocationEntity>().AsNoTracking().AnyAsync(
                x => x.Id == location && x.BranchId == s.Branch.BranchId && x.IsActive && x.Branch.IsActive, ct))
            throw Denied();
    }

    private static bool TableExists(SqliteTransaction tx, string name)
    {
        using var cmd = Command(tx, "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = $name");
        cmd.Parameters.AddWithValue("$name", name);
        return cmd.ExecuteScalar() is not null;
    }

    private static SqliteCommand Command(SqliteTransaction tx, string sql)
    {
        var cmd = tx.Connection!.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        return cmd;
    }

    private static void BindScope(SqliteCommand cmd, BranchInventoryWriteScope s, string location)
    {
        cmd.Parameters.AddWithValue("$tenant", s.Branch.TenantId);
        cmd.Parameters.AddWithValue("$branch", s.Branch.BranchId);
        cmd.Parameters.AddWithValue("$user", s.UserId);
        cmd.Parameters.AddWithValue("$location", location);
    }

    private static void BindReceipt(SqliteCommand cmd, BranchInventoryWriteScope scope,
        BranchInventoryPendingAdjustment captured, BranchInventoryPendingAcceptance accepted)
    {
        BindScope(cmd, scope, captured.StockLocationId);
        cmd.Parameters.AddWithValue("$key", captured.IdempotencyKey);
        cmd.Parameters.AddWithValue("$accepted", accepted.AcceptanceId);
        cmd.Parameters.AddWithValue("$database", captured.DatabaseInstanceId.ToString("D"));
        cmd.Parameters.AddWithValue("$digest", captured.PayloadSha256);
        cmd.Parameters.AddWithValue("$batch", accepted.ServerBatchId);
    }

    private static string Digest(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    private static UnauthorizedAccessException Denied() => new("The pending adjustment or acceptance is not currently authorized.");
}
