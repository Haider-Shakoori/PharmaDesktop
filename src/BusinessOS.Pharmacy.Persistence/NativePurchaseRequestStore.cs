using System.Text.Json;
using BusinessOS.Pharmacy.Application.Abstractions.Authentication;
using BusinessOS.Pharmacy.Application.Abstractions.Sync;
using BusinessOS.Pharmacy.Application.Abstractions.Time;
using BusinessOS.Pharmacy.Domain.Authentication;
using BusinessOS.Pharmacy.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

namespace BusinessOS.Pharmacy.Persistence;

public sealed class NativePurchaseRequestStore(
    IDbContextFactory<PharmacyDbContext> factory, IUserSessionService sessions, IClock clock)
    : INativePurchaseRequestStore
{
    private const string PendingStatus = "native_purchase_pending";
    private static readonly string[] Types = ["purchase.return.v1", "purchase.correction.v1", "purchase.correction.complete.v1", "native.csv.import.v1"];

    public async Task<CloudSyncOutboxItem?> PendingAsync(CancellationToken cancellationToken = default)
    {
        var user = Current();
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var row = await db.Set<CloudSyncOutboxEntity>().AsNoTracking().SingleOrDefaultAsync(
            x => x.TenantId == user.TenantId && x.ActorUserId == user.UserId &&
                x.Status == PendingStatus && Types.Contains(x.EventType), cancellationToken);
        if (row is not null) DemandCommand(user, row.EventType, row.PayloadJson);
        return row is null ? null : new(row.Id, row.TenantId, row.ActorUserId,
            row.EventType, row.IdempotencyKey, row.PayloadJson, row.AttemptCount, row.CreatedAt);
    }

    public async Task RetainAsync(CloudSyncOutboxItem item, CancellationToken cancellationToken = default)
    {
        var user = Current();
        ArgumentNullException.ThrowIfNull(item);
        if (!Types.Contains(item.EventType) || item.TenantId != user.TenantId ||
            item.ActorUserId != user.UserId || !Guid.TryParse(item.IdempotencyKey, out var key) ||
            key == Guid.Empty || item.PayloadJson.Length > 65536)
            throw new InvalidOperationException("The purchase request does not belong to this authorized user.");
        DemandCommand(user, item.EventType, item.PayloadJson);
        using var json = JsonDocument.Parse(item.PayloadJson);
        var payload = json.RootElement;
        if (payload.GetProperty("actor_id").GetString() != user.UserId ||
            payload.GetProperty("idempotency_key").GetString() != item.IdempotencyKey)
            throw new InvalidOperationException("The retained purchase identity does not match.");
        if (item.EventType == "purchase.return.v1" &&
            payload.GetProperty("confirmed_refund").GetString() != "0.0000" &&
            !user.HasPermission("purchases.pay"))
            throw new InvalidOperationException("Supplier refund permission is required.");

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        if (db.StandaloneWriteGuard is not null)
            throw new InvalidOperationException("Standalone purchases do not use cloud requests.");
        await using var transaction = await InventoryWriteTransaction.BeginAsync(db, cancellationToken);
        var existing = await db.Set<CloudSyncOutboxEntity>().SingleOrDefaultAsync(
            x => x.TenantId == user.TenantId && x.IdempotencyKey == item.IdempotencyKey, cancellationToken);
        if (existing is not null)
        {
            if (existing.ActorUserId != user.UserId || existing.EventType != item.EventType ||
                existing.PayloadJson != item.PayloadJson || existing.Status != PendingStatus)
                throw new InvalidOperationException("Purchase key is already used; review the original receipt.");
        }
        else
        {
            if (await db.Set<CloudSyncOutboxEntity>().AnyAsync(x => x.TenantId == user.TenantId &&
                    x.ActorUserId == user.UserId && x.Status == PendingStatus, cancellationToken))
                throw new InvalidOperationException("Resolve the original pending purchase command first.");
            db.Add(new CloudSyncOutboxEntity
            {
                Id = Guid.CreateVersion7().ToString(), TenantId = user.TenantId, ActorUserId = user.UserId,
                EventType = item.EventType, IdempotencyKey = item.IdempotencyKey, PayloadJson = item.PayloadJson,
                Status = PendingStatus, CreatedAt = clock.UtcNow, UpdatedAt = clock.UtcNow
            });
            await db.SaveChangesAsync(cancellationToken);
        }
        await InventoryWriteTransaction.CommitAsync(db, transaction, cancellationToken);
    }

    public async Task RecordAcceptedAsync(string key, string serverId, CancellationToken cancellationToken = default)
    {
        var user = Current();
        ArgumentException.ThrowIfNullOrWhiteSpace(serverId);
        if (serverId.Length > 100) throw new ArgumentException("Invalid server receipt.");
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await InventoryWriteTransaction.BeginAsync(db, cancellationToken);
        var row = await db.Set<CloudSyncOutboxEntity>().SingleOrDefaultAsync(x =>
            x.TenantId == user.TenantId && x.ActorUserId == user.UserId && x.IdempotencyKey == key &&
            Types.Contains(x.EventType), cancellationToken)
            ?? throw new InvalidOperationException("Original purchase command is missing.");
        DemandCommand(user, row.EventType, row.PayloadJson);
        if (row.Status == "synced" && row.ServerId == serverId)
            return;
        if (row.Status != PendingStatus)
            throw new InvalidOperationException("Purchase acknowledgement conflicts with the retained command.");
        row.Status = "synced";
        row.ServerId = serverId;
        row.UpdatedAt = clock.UtcNow;
        await db.SaveChangesAsync(cancellationToken);
        await InventoryWriteTransaction.CommitAsync(db, transaction, cancellationToken);
    }

    private UserSessionSnapshot Current()
    {
        var user = sessions.Current;
        if (user is null || !user.IsValidAt(clock.UtcNow))
            throw new InvalidOperationException("Current signed-in authority is required.");
        return user;
    }

    private static void DemandCommand(UserSessionSnapshot user, string type, string payloadJson)
    {
        using var json = JsonDocument.Parse(payloadJson);
        if (type == "native.csv.import.v1")
        {
            var kind = json.RootElement.GetProperty("kind").GetString();
            if (kind == "medicines" && user.HasPermission("medicines.manage")) return;
            if (kind == "inventory" && user.HasPermission("inventory.manage") &&
                user.HasPermission("inventory.adjust") && user.HasPermission("accounting.manage")) return;
            throw new InvalidOperationException("CSV import authority is required.");
        }
        if (type == "purchase.correction.complete.v1" &&
            (!user.HasPermission("purchases.approve") || !user.HasPermission("inventory.manage")))
            throw new InvalidOperationException("Correction completion requires purchase approval and inventory posting permission.");
        if (!user.HasPermission("purchases.manage") || !user.HasPermission("inventory.adjust") ||
            !user.HasPermission("accounting.manage") ||
            (type == "purchase.return.v1" && json.RootElement.GetProperty("confirmed_refund").GetString() != "0.0000" &&
                !user.HasPermission("purchases.pay")))
            throw new InvalidOperationException("Current purchasing authority is required.");
    }
}
