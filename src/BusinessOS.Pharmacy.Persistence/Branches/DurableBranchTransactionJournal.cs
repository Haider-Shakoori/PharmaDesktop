using System.Text.Json;
using BusinessOS.Pharmacy.Application.Abstractions.Accounting;
using BusinessOS.Pharmacy.Application.Abstractions.Authentication;
using BusinessOS.Pharmacy.Application.Abstractions.Branches;
using BusinessOS.Pharmacy.Application.Abstractions.Purchasing;
using BusinessOS.Pharmacy.Application.Abstractions.Sales;
using BusinessOS.Pharmacy.Application.Abstractions.Time;
using BusinessOS.Pharmacy.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

namespace BusinessOS.Pharmacy.Persistence;

public enum BranchTransactionKind { Sale, Purchase, Expense }
public sealed record PendingBranchTransaction(Guid IntentId, BranchTransactionKind Kind, string LocationId);
public sealed record BranchTransactionConfirmation(Guid IntentId, BranchTransactionKind Kind, string ResultId);

/// <summary>Opt-in journal in the same verified operational database. An intent is persisted before
/// submission and never edited, deleted, re-keyed, or reassigned. The transaction services replay
/// the exact persisted request if a crash occurs after the operation commits but before confirmation.
/// No automatic retries or legacy host registration.</summary>
public sealed class DurableBranchTransactionJournal(IDbContextFactory<PharmacyDbContext> database,
    IBranchOperationAuthority workspace, IUserSessionService staff, IPermissionAuthorizer permissions,
    IClock clock, bool enabled = false)
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private static readonly JsonSerializerOptions Json = new() { MaxDepth = 24 };
    private const string Schema = """
        CREATE TABLE IF NOT EXISTS branch_transaction_intents_v1(
            id TEXT PRIMARY KEY NOT NULL, tenant TEXT NOT NULL, database_id TEXT NOT NULL,
            actor TEXT NOT NULL, activation TEXT NOT NULL, device TEXT NOT NULL, branch TEXT NOT NULL,
            location TEXT NOT NULL, revision TEXT NOT NULL, kind TEXT NOT NULL, payload TEXT NOT NULL,
            result_id TEXT NULL);
        """;

    public Task PrepareSaleAsync(Guid id, PosCheckoutRequest request, CancellationToken ct = default) =>
        PrepareAsync(id, BranchTransactionKind.Sale, request.StockLocationId,
            request with { IdempotencyKey = OperationKey(id), Lines = request.Lines.ToArray(), Payments = request.Payments.ToArray() }, ct);

    public Task PreparePurchaseAsync(Guid id, CompletePurchaseRequest request, CancellationToken ct = default) =>
        PrepareAsync(id, BranchTransactionKind.Purchase, null,
            request with { BranchOperationId = id, Lines = request.Lines.ToArray() }, ct);

    public Task PrepareExpenseAsync(Guid id, PostExpenseRequest request, CancellationToken ct = default) =>
        PrepareAsync(id, BranchTransactionKind.Expense, request.StockLocationId,
            request with { IdempotencyKey = OperationKey(id) }, ct);

    private async Task PrepareAsync<T>(Guid id, BranchTransactionKind kind, string? location, T request, CancellationToken ct)
    {
        if (id == Guid.Empty) throw Denied();
        var scope = Capture(kind, location);
        var body = JsonSerializer.Serialize(request, Json);
        if (body.Length > 262144) throw Denied();
        var intent = new Intent(id, kind, Identity(scope), body, null);
        await gate.WaitAsync(ct);
        try
        {
            await using var db = await database.CreateDbContextAsync(ct);
            await using var tx = await InventoryWriteTransaction.BeginAsync(db, ct);
            await VerifyDatabaseAsync(db, scope, ct);
            using var cmd = tx.Connection!.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = Schema;
            await cmd.ExecuteNonQueryAsync(ct);
            cmd.CommandText = """
                INSERT INTO branch_transaction_intents_v1(id,tenant,database_id,actor,activation,device,branch,location,revision,kind,payload)
                VALUES($id,$tenant,$database,$actor,$activation,$device,$branch,$location,$revision,$kind,$payload)
                ON CONFLICT(id) DO NOTHING
                """;
            Bind(cmd, intent);
            await cmd.ExecuteNonQueryAsync(ct);
            var existing = await ReadAsync(db, tx, id, ct);
            if (existing is null || (existing with { ResultId = null }) != intent) throw Denied();
            Commit(scope, kind, db, tx, ct);
        }
        finally { gate.Release(); }
    }

    public async Task<IReadOnlyList<PendingBranchTransaction>> ListPendingAsync(CancellationToken ct = default)
    {
        var initial = Capture(null, null);
        var identity = Identity(initial);
        await using var db = await database.CreateDbContextAsync(ct);
        await using var tx = await InventoryWriteTransaction.BeginAsync(db, ct);
        await VerifyDatabaseAsync(db, initial, ct);
        using var cmd = tx.Connection!.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='branch_transaction_intents_v1'";
        var pending = new List<PendingBranchTransaction>();
        if (await cmd.ExecuteScalarAsync(ct) is not null)
        {
            cmd.CommandText = """
                SELECT id,kind,location FROM branch_transaction_intents_v1
                WHERE tenant=$tenant AND database_id=$database AND actor=$actor AND activation=$activation
                  AND device=$device AND branch=$branch AND location=$location AND revision=$revision AND result_id IS NULL
                ORDER BY id
                """;
            BindIdentity(cmd, identity);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var kind = ParseKind(reader.GetString(1));
                if (initial.Permissions.Contains(Permission(kind)) && staff.Current?.Permissions.Contains(Permission(kind)) == true)
                    pending.Add(new(Guid.ParseExact(reader.GetString(0), "D"), kind, reader.GetString(2)));
            }
        }
        await tx.RollbackAsync(ct);
        DemandSame(initial, Capture(null, null));
        return pending.AsReadOnly();
    }

    public async Task<BranchTransactionConfirmation> SubmitAsync(Guid id, CancellationToken ct = default)
    {
        if (id == Guid.Empty) throw Denied();
        await gate.WaitAsync(ct);
        try
        {
            var scope = Capture(null, null);
            Intent original;
            await using (var db = await database.CreateDbContextAsync(ct))
            await using (var tx = await InventoryWriteTransaction.BeginAsync(db, ct))
            {
                await VerifyDatabaseAsync(db, scope, ct);
                original = await ReadAsync(db, tx, id, ct) ?? throw Denied();
                if (original.Owner != Identity(scope)) throw Denied();
                await tx.RollbackAsync(ct);
            }
            DemandSame(scope, Capture(original.Kind, original.Owner.Location));
            if (original.ResultId is { } prior) return new(id, original.Kind, prior);

            // Pin every underlying service check to this exact selection generation.
            // An A→B→A switch cannot redirect the already prepared request.
            var pinned = new PinnedAuthority(workspace, scope);
            var service = new ConnectedBranchTransactionServices(database, pinned, staff, permissions, clock, enableScopedTransactions: true);
            string result = original.Kind switch
            {
                BranchTransactionKind.Sale => (await service.CheckoutAsync(Decode<PosCheckoutRequest>(original), ct)).Sale.Id,
                BranchTransactionKind.Purchase => await service.CompletePurchaseAsync(Decode<CompletePurchaseRequest>(original), ct),
                BranchTransactionKind.Expense => (await service.PostExpenseAsync(Decode<PostExpenseRequest>(original), ct)).Expense.Id,
                _ => throw Denied(),
            };
            if (string.IsNullOrWhiteSpace(result) || result.Length > 128) throw Denied();
            // If authorization was lost after the operation committed, leave the
            // command pending. Replay is safe through the underlying stable key.
            DemandSame(scope, Capture(original.Kind, original.Owner.Location));
            await using var final = await database.CreateDbContextAsync(ct);
            await using var write = await InventoryWriteTransaction.BeginAsync(final, ct);
            await VerifyDatabaseAsync(final, scope, ct);
            var current = await ReadAsync(final, write, id, ct) ?? throw Denied();
            if ((current with { ResultId = null }) != original || (current.ResultId is not null && current.ResultId != result))
                throw Denied();
            using var cmd = write.Connection!.CreateCommand();
            cmd.Transaction = write;
            cmd.CommandText = "UPDATE branch_transaction_intents_v1 SET result_id=$result WHERE id=$id AND result_id IS NULL";
            cmd.Parameters.AddWithValue("$result", result);
            cmd.Parameters.AddWithValue("$id", id.ToString("D"));
            await cmd.ExecuteNonQueryAsync(ct);
            Commit(scope, original.Kind, final, write, ct);
            return new(id, original.Kind, result);
        }
        finally { gate.Release(); }
    }

    private static T Decode<T>(Intent original) where T : class
    {
        var request = JsonSerializer.Deserialize<T>(original.Payload, Json) ?? throw Denied();
        if (request switch
        {
            PosCheckoutRequest sale => sale.IdempotencyKey != OperationKey(original.Id) || sale.StockLocationId != original.Owner.Location,
            CompletePurchaseRequest purchase => purchase.BranchOperationId != original.Id,
            PostExpenseRequest expense => expense.IdempotencyKey != OperationKey(original.Id) || expense.StockLocationId != original.Owner.Location,
            _ => true,
        }) throw Denied();
        return request;
    }

    private BranchOperationScope Capture(BranchTransactionKind? kind, string? location) => workspace.WithCurrent(s =>
    {
        var user = staff.Current;
        if (!enabled || user is null || !user.IsValidAt(clock.UtcNow) || user.UserId != s.UserId ||
            user.TenantId != s.Branch.TenantId || user.ActivationId != s.ActivationId || user.DeviceId != s.DeviceId ||
            s.Branch.DatabaseInstanceId == Guid.Empty || s.Branch.AccessStamp == Guid.Empty ||
            s.Revision is not { Length: 64 } || string.IsNullOrWhiteSpace(s.SessionBinding) ||
            s.SelectedLocationId is not { } selected || !s.Branch.AllowedLocationIds.Contains(selected) ||
            (location is not null && location != selected) ||
            (kind is { } k && (!user.Permissions.Contains(Permission(k)) || !s.Permissions.Contains(Permission(k)))))
            throw Denied();
        return s;
    });

    private static async Task VerifyDatabaseAsync(PharmacyDbContext db, BranchOperationScope scope, CancellationToken ct)
    {
        if (!await db.Set<LocalDatabaseIdentityEntity>().AsNoTracking().AnyAsync(x =>
                x.Id == 1 && x.TenantId == scope.Branch.TenantId && x.DatabaseInstanceId == scope.Branch.DatabaseInstanceId, ct) ||
            !await db.Set<StockLocationEntity>().AsNoTracking().AnyAsync(x => x.Id == scope.SelectedLocationId &&
                x.BranchId == scope.Branch.BranchId && x.IsActive && x.Branch.IsActive, ct))
            throw Denied();
    }

    private void Commit(BranchOperationScope expected, BranchTransactionKind kind, PharmacyDbContext db,
        Microsoft.Data.Sqlite.SqliteTransaction tx, CancellationToken ct) => workspace.WithCurrent(_ =>
        {
            DemandSame(expected, Capture(kind, expected.SelectedLocationId));
            InventoryWriteTransaction.Commit(db, tx, ct);
            return true;
        });

    private static void DemandSame(BranchOperationScope expected, BranchOperationScope current)
    {
        if (Identity(expected) != Identity(current) || expected.SessionBinding != current.SessionBinding ||
            expected.Branch.AccessStamp != current.Branch.AccessStamp ||
            !expected.Branch.AllowedLocationIds.SetEquals(current.Branch.AllowedLocationIds) ||
            !expected.Permissions.SetEquals(current.Permissions))
            throw Denied();
    }

    private sealed class PinnedAuthority(IBranchOperationAuthority inner, BranchOperationScope expected) : IBranchOperationAuthority
    {
        public T WithCurrent<T>(Func<BranchOperationScope, T> operation) => inner.WithCurrent(current =>
        {
            DemandSame(expected, current);
            return operation(current);
        });
    }

    private static async Task<Intent?> ReadAsync(PharmacyDbContext db, Microsoft.Data.Sqlite.SqliteTransaction tx,
        Guid id, CancellationToken ct)
    {
        using var cmd = tx.Connection!.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='branch_transaction_intents_v1'";
        if (await cmd.ExecuteScalarAsync(ct) is null) return null;
        cmd.CommandText = """
            SELECT tenant,database_id,actor,activation,device,branch,location,revision,kind,payload,result_id
            FROM branch_transaction_intents_v1 WHERE id=$id
            """;
        cmd.Parameters.AddWithValue("$id", id.ToString("D"));
        await using var row = await cmd.ExecuteReaderAsync(ct);
        if (!await row.ReadAsync(ct)) return null;
        return new(id, ParseKind(row.GetString(8)), new(row.GetString(0), row.GetString(1), row.GetString(2),
            row.GetString(3), row.GetString(4), row.GetString(5), row.GetString(6), row.GetString(7)),
            row.GetString(9), row.IsDBNull(10) ? null : row.GetString(10));
    }

    private static void Bind(Microsoft.Data.Sqlite.SqliteCommand command, Intent intent)
    {
        BindIdentity(command, intent.Owner);
        command.Parameters.AddWithValue("$id", intent.Id.ToString("D"));
        command.Parameters.AddWithValue("$kind", intent.Kind.ToString());
        command.Parameters.AddWithValue("$payload", intent.Payload);
    }

    private static void BindIdentity(Microsoft.Data.Sqlite.SqliteCommand cmd, Owner owner)
    {
        cmd.Parameters.AddWithValue("$tenant", owner.Tenant);
        cmd.Parameters.AddWithValue("$database", owner.Database);
        cmd.Parameters.AddWithValue("$actor", owner.Actor);
        cmd.Parameters.AddWithValue("$activation", owner.Activation);
        cmd.Parameters.AddWithValue("$device", owner.Device);
        cmd.Parameters.AddWithValue("$branch", owner.Branch);
        cmd.Parameters.AddWithValue("$location", owner.Location);
        cmd.Parameters.AddWithValue("$revision", owner.Revision);
    }

    private static Owner Identity(BranchOperationScope s) => new(s.Branch.TenantId, s.Branch.DatabaseInstanceId.ToString("D"),
        s.UserId, s.ActivationId, s.DeviceId, s.Branch.BranchId, s.SelectedLocationId ?? throw Denied(), s.Revision ?? throw Denied());
    private static BranchTransactionKind ParseKind(string text) => text switch
    {
        "Sale" => BranchTransactionKind.Sale, "Purchase" => BranchTransactionKind.Purchase,
        "Expense" => BranchTransactionKind.Expense, _ => throw Denied(),
    };
    private static string Permission(BranchTransactionKind kind) => kind switch
    {
        BranchTransactionKind.Sale => "pos.sell", BranchTransactionKind.Purchase => "purchases.manage",
        BranchTransactionKind.Expense => "accounting.manage", _ => throw Denied(),
    };
    private static string OperationKey(Guid id) => "branch-op-" + id.ToString("N");
    private static UnauthorizedAccessException Denied() => new("The durable branch command or current authority did not match.");
    private sealed record Owner(string Tenant, string Database, string Actor, string Activation, string Device,
        string Branch, string Location, string Revision);
    private sealed record Intent(Guid Id, BranchTransactionKind Kind, Owner Owner, string Payload, string? ResultId);
}
