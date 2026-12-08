using System.Text.Json;
using BusinessOS.Pharmacy.Application.Abstractions.Sync;
using BusinessOS.Pharmacy.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

namespace BusinessOS.Pharmacy.Persistence.Branches;

public sealed record BranchStockMetadataGrant(BranchSyncScope Scope, Guid DatabaseInstanceId, Guid AuthorityGeneration);

public interface IBranchStockMetadataAuthority
{
    // The generation changes on every authorization or branch selection transition,
    // including A→B→A. Serialize the callback with those transitions.
    void CommitMetadata(BranchStockMetadataGrant expected, Action commit, CancellationToken ct);
}

/// <summary>
/// Explicit, non-registered writer for existing stock-location display metadata.
/// Never creates locations, changes stock balance, or marks sale events accepted.
/// </summary>
public sealed class BranchStockMetadataMaterializer(
    IDbContextFactory<PharmacyDbContext> factory, IBranchStockMetadataAuthority authority, bool enabled = false)
{
    public async Task ApplyAsync(BranchStockMetadataGrant grant, string? expectedCursor, string? nextCursor,
        IReadOnlyList<CloudSyncRemoteRecord> rows, CancellationToken ct = default)
    {
        if (!enabled || grant.DatabaseInstanceId == Guid.Empty || grant.AuthorityGeneration == Guid.Empty)
            throw new InvalidOperationException("The branch metadata writer has no current authority.");
        if (rows.Count > 250 || nextCursor is { Length: > 1000 } ||
            (rows.Count > 0 && (string.IsNullOrWhiteSpace(nextCursor) || nextCursor == expectedCursor)) ||
            (expectedCursor is not null && nextCursor is null) ||
            rows.Select(row => row.ServerId).Distinct(StringComparer.Ordinal).Count() != rows.Count)
            throw new InvalidOperationException("The branch metadata page is not checkpointable.");

        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await InventoryWriteTransaction.BeginAsync(db, ct);
        if (!await db.Set<LocalDatabaseIdentityEntity>().AsNoTracking().AnyAsync(
                row => row.Id == 1 && row.TenantId == grant.Scope.TenantId && row.DatabaseInstanceId == grant.DatabaseInstanceId, ct)
            || !await db.Set<BranchEntity>().AsNoTracking().AnyAsync(
                row => row.Id == grant.Scope.BranchId && row.IsActive, ct))
            throw new InvalidOperationException("The branch metadata does not match the local pharmacy.");

        // Only the opt-in writer provisions its dedicated cursor table, inside the
        // verified transaction. Legacy cursors and pharmacy schemas are untouched.
        var connection = db.Database.GetDbConnection();
        await using var checkpoint = connection.CreateCommand();
        checkpoint.Transaction = tx;
        checkpoint.CommandText = "CREATE TABLE IF NOT EXISTS branch_stock_metadata_checkpoints (scope_key TEXT PRIMARY KEY NOT NULL, cursor TEXT NULL)";
        await checkpoint.ExecuteNonQueryAsync(ct);
        checkpoint.CommandText = "SELECT cursor FROM branch_stock_metadata_checkpoints WHERE scope_key=@scope";
        var scopeParameter = checkpoint.CreateParameter();
        scopeParameter.ParameterName = "@scope";
        scopeParameter.Value = grant.Scope.ScopeKey;
        checkpoint.Parameters.Add(scopeParameter);
        if (await checkpoint.ExecuteScalarAsync(ct) as string != expectedCursor)
            throw new InvalidOperationException("The operational branch metadata checkpoint was superseded.");

        foreach (var record in rows)
        {
            using var document = JsonDocument.Parse(record.PayloadJson);
            var id = Exact(document.RootElement, "id", 36);
            var branchId = Exact(document.RootElement, "branch_id", 36);
            var name = Exact(document.RootElement, "name", 160);
            if (id != record.ServerId || branchId != grant.Scope.BranchId || !grant.Scope.IncludesLocation(id)
                || record.ServerUpdatedAt is not { } updated)
                throw new InvalidOperationException("The stock location is outside the exact authorized branch page.");

            var query = db.Set<StockLocationEntity>().Where(row => row.Id == id && row.BranchId == branchId && row.IsActive);
            var existing = await query.AsNoTracking().SingleOrDefaultAsync(ct);
            if (existing is null || existing.UpdatedAt > updated || (existing.UpdatedAt == updated && existing.Name != name))
                throw new InvalidOperationException("The exact stock location is unresolved or has newer local metadata.");
            if (existing.UpdatedAt != updated &&
                await query.ExecuteUpdateAsync(set => set.SetProperty(row => row.Name, name).SetProperty(row => row.UpdatedAt, updated), ct) != 1)
                throw new InvalidOperationException("The stock location changed before it could be updated.");
        }

        // The cursor lives in the same operational transaction as the metadata
        // and never reads or writes the legacy tenant-wide cursor table.
        checkpoint.CommandText = """
            INSERT INTO branch_stock_metadata_checkpoints(scope_key,cursor) VALUES(@scope,@cursor)
            ON CONFLICT(scope_key) DO UPDATE SET cursor=excluded.cursor
            """;
        var cursorParameter = checkpoint.CreateParameter();
        cursorParameter.ParameterName = "@cursor";
        cursorParameter.Value = (object?)nextCursor ?? DBNull.Value;
        checkpoint.Parameters.Add(cursorParameter);
        await checkpoint.ExecuteNonQueryAsync(ct);
        var committed = false;
        authority.CommitMetadata(grant, () =>
        {
            ct.ThrowIfCancellationRequested();
            InventoryWriteTransaction.Commit(db, tx, ct);
            committed = true;
        }, ct);
        if (!committed) throw new InvalidOperationException("Branch authority did not commit the metadata page.");
    }

    private static string Exact(JsonElement row, string field, int limit)
    {
        if (row.ValueKind == JsonValueKind.Object)
        {
            var matches = row.EnumerateObject().Where(property => property.NameEquals(field)).Take(2).ToArray();
            if (matches.Length == 1 && matches[0].Value.ValueKind == JsonValueKind.String &&
                matches[0].Value.GetString() is { Length: > 0 } value && value.Length <= limit && !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl))
                return value;
        }

        throw new InvalidOperationException("A stock location has ambiguous or missing metadata.");
    }
}
