using System.Text.Json;
using BusinessOS.Pharmacy.Application.Abstractions.Authentication;
using BusinessOS.Pharmacy.Application.Abstractions.Branches;
using BusinessOS.Pharmacy.Application.Abstractions.Sync;
using BusinessOS.Pharmacy.Application.Abstractions.Time;
using BusinessOS.Pharmacy.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

namespace BusinessOS.Pharmacy.Persistence;

/// <summary>Explicit connected sale outbox; no legacy repair, re-keying, deletion or rejection updates.
/// Only exact, provably branch-owned completed sales are eligible. Unsupported work is retained.
/// </summary>
public sealed class BranchOriginalSaleOutbox(IDbContextFactory<PharmacyDbContext> database,
    IBranchOperationAuthority workspace, IUserSessionService staff, IClock clock) : IBranchOriginalSaleOutbox
{
    public async Task<IReadOnlyList<CloudSyncOutboxItem>> ReadPendingAsync(BranchSyncScope expected,
        CancellationToken ct = default)
    {
        var scope = Demand(expected);
        await using var db = await database.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await VerifyDatabaseAsync(db, scope, ct);
        var rows = await db.Set<CloudSyncOutboxEntity>().AsNoTracking()
            .Where(x => x.TenantId == expected.TenantId && x.ActorUserId == expected.UserId &&
                x.EventType == "sale.completed" && x.Status == "pending")
            .OrderBy(x => x.Id).ToListAsync(ct);
        var eligible = new List<CloudSyncOutboxItem>();
        foreach (var row in rows)
        {
            if (row.NextAttemptAt > clock.UtcNow) continue;
            var original = ToItem(row);
            if (await VerifySaleAsync(db, scope, original, ct)) eligible.Add(original);
            if (eligible.Count == 25) break;
        }
        await tx.RollbackAsync(ct);
        Demand(expected);
        return eligible.AsReadOnly();
    }

    public async Task AcceptOriginalAsync(BranchSyncScope expected, CloudSyncOutboxItem original,
        string? serverId, DateTimeOffset? serverUpdatedAt, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(serverId) || serverId.Length > 100 || serverId.Any(char.IsControl))
            throw Denied();
        var scope = Demand(expected);
        await using var db = await database.CreateDbContextAsync(ct);
        await using var tx = await InventoryWriteTransaction.BeginAsync(db, ct);
        await VerifyDatabaseAsync(db, scope, ct);
        var row = await db.Set<CloudSyncOutboxEntity>().SingleOrDefaultAsync(x => x.Id == original.Id, ct);
        if (row is null || ToItem(row) != original || !await VerifySaleAsync(db, scope, original, ct))
            throw Denied();
        if (row.Status == "synced")
        {
            if (row.ServerId != serverId) throw Denied();
            Demand(expected);
            return;
        }
        if (row.Status != "pending") throw Denied();
        row.Status = "synced";
        row.ServerId = serverId;
        row.ServerUpdatedAt = serverUpdatedAt;
        row.NextAttemptAt = null;
        row.LastErrorCode = null;
        row.LastErrorMessage = null;
        row.UpdatedAt = clock.UtcNow;
        await db.SaveChangesAsync(ct);
        // The same workspace mutex fences the final commit against branch switches.
        workspace.WithCurrent(current =>
        {
            Check(expected, current);
            if (current.Branch.DatabaseInstanceId != scope.Branch.DatabaseInstanceId) throw Denied();
            InventoryWriteTransaction.Commit(db, tx, ct);
            return true;
        });
    }

    private BranchOperationScope Demand(BranchSyncScope expected) => workspace.WithCurrent(s =>
    {
        Check(expected, s);
        return s;
    });

    private void Check(BranchSyncScope expected, BranchOperationScope s)
    {
        var user = staff.Current;
        if (user is null || !user.IsValidAt(clock.UtcNow) || user.UserId != s.UserId ||
            user.TenantId != s.Branch.TenantId || user.ActivationId != s.ActivationId ||
            user.DeviceId != s.DeviceId || !user.Permissions.Contains("pos.sell") ||
            !s.Permissions.Contains("pos.sell") || s.Revision is null ||
            s.Branch.DatabaseInstanceId == Guid.Empty || s.Branch.AccessStamp == Guid.Empty ||
            !expected.Matches(new BranchSyncScope(s.Branch.TenantId, s.UserId, s.ActivationId,
                s.Branch.BranchId, s.Revision, s.Branch.AllowedLocationIds, true, s.Branch.AccessStamp)))
            throw Denied();
    }

    private static async Task VerifyDatabaseAsync(PharmacyDbContext db, BranchOperationScope s, CancellationToken ct)
    {
        if (!await db.Set<LocalDatabaseIdentityEntity>().AsNoTracking().AnyAsync(x =>
                x.Id == 1 && x.TenantId == s.Branch.TenantId && x.DatabaseInstanceId == s.Branch.DatabaseInstanceId, ct) ||
            !await db.Set<BranchEntity>().AsNoTracking().AnyAsync(x => x.Id == s.Branch.BranchId && x.IsActive, ct))
            throw Denied();
    }

    private static async Task<bool> VerifySaleAsync(PharmacyDbContext db, BranchOperationScope s,
        CloudSyncOutboxItem item, CancellationToken ct)
    {
        if (item.TenantId != s.Branch.TenantId || item.ActorUserId != s.UserId ||
            item.EventType != "sale.completed" || string.IsNullOrWhiteSpace(item.IdempotencyKey)) return false;
        string? id, location;
        try
        {
            using var json = JsonDocument.Parse(item.PayloadJson);
            var root = json.RootElement;
            id = Text(root, "local_id");
            location = Text(root, "stock_location_id");
            if (id is null || location is null || !s.Branch.AllowedLocationIds.Contains(location) ||
                Text(root, "idempotency_key") != item.IdempotencyKey || Text(root, "cashier_user_id", true) != s.UserId)
                return false;
        }
        catch (JsonException) { return false; }
        return await db.Set<SaleEntity>().AsNoTracking().AnyAsync(x => x.Id == id &&
            x.IdempotencyKey == item.IdempotencyKey && x.CreatedBy == s.UserId && x.Status == "completed" &&
            x.StockLocationId == location && x.StockLocation.IsActive &&
            x.StockLocation.BranchId == s.Branch.BranchId, ct);
    }

    private static string? Text(JsonElement row, string key, bool numeric = false)
    {
        if (row.ValueKind != JsonValueKind.Object) return null;
        var values = row.EnumerateObject().Where(x => x.NameEquals(key)).Take(2).ToArray();
        if (values.Length != 1) return null;
        var v = values[0].Value;
        return v.ValueKind == JsonValueKind.String ? v.GetString() :
            numeric && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out _) ? v.GetRawText() : null;
    }

    private static CloudSyncOutboxItem ToItem(CloudSyncOutboxEntity row) =>
        new(row.Id, row.TenantId, row.ActorUserId, row.EventType, row.IdempotencyKey,
            row.PayloadJson, row.AttemptCount, row.CreatedAt);

    private static UnauthorizedAccessException Denied() => new("The original sale or current branch authorization could not be verified.");
}
