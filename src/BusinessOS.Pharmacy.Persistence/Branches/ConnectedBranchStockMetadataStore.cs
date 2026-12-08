using BusinessOS.Pharmacy.Application.Abstractions.Authentication;
using BusinessOS.Pharmacy.Application.Abstractions.Branches;
using BusinessOS.Pharmacy.Application.Abstractions.Sync;
using BusinessOS.Pharmacy.Application.Abstractions.Time;
using BusinessOS.Pharmacy.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace BusinessOS.Pharmacy.Persistence.Branches;

/// <summary>Opt-in operational pull store for existing stock-location display metadata only.
/// Unsupported streams, stock balance changes and acknowledgements have no fallback.</summary>
public sealed class ConnectedBranchStockMetadataStore(IDbContextFactory<PharmacyDbContext> database,
    IBranchOperationAuthority workspace, IUserSessionService staff, IClock clock) :
    IBranchCloudSyncStore, IBranchStockMetadataAuthority
{
    public async Task<string?> ReadCheckpointAsync(BranchSyncScope expected, string stream, CancellationToken ct)
    {
        RequireStream(stream);
        var grant = Capture(expected);
        await using var db = await database.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (!await db.Set<LocalDatabaseIdentityEntity>().AsNoTracking().AnyAsync(x =>
                x.Id == 1 && x.TenantId == expected.TenantId && x.DatabaseInstanceId == grant.DatabaseInstanceId, ct) ||
            !await db.Set<BranchEntity>().AsNoTracking().AnyAsync(x => x.Id == expected.BranchId && x.IsActive, ct))
            throw Denied();
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.Transaction = tx.GetDbTransaction();
        command.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name='branch_stock_metadata_checkpoints'";
        string? cursor = null;
        if (await command.ExecuteScalarAsync(ct) is not null)
        {
            command.CommandText = "SELECT cursor FROM branch_stock_metadata_checkpoints WHERE scope_key=@scope";
            var parameter = command.CreateParameter();
            parameter.ParameterName = "@scope";
            parameter.Value = expected.ScopeKey;
            command.Parameters.Add(parameter);
            cursor = await command.ExecuteScalarAsync(ct) as string;
        }
        await tx.RollbackAsync(ct);
        DemandSame(grant, Capture(expected));
        return cursor;
    }

    public Task ApplyPageAsync(BranchSyncScope expected, string stream, string? expectedCursor, string? nextCursor,
        IReadOnlyList<CloudSyncRemoteRecord> records, CancellationToken ct)
    {
        RequireStream(stream);
        return new BranchStockMetadataMaterializer(database, this, enabled: true)
            .ApplyAsync(Capture(expected), expectedCursor, nextCursor, records, ct);
    }

    public Task AcceptOriginalAsync(BranchSyncScope scope, CloudSyncOutboxItem original,
        string? serverId, DateTimeOffset? serverUpdatedAt, CancellationToken ct) => throw Denied();

    public void CommitMetadata(BranchStockMetadataGrant expected, Action commit, CancellationToken ct)
    {
        workspace.WithCurrent(s =>
        {
            ct.ThrowIfCancellationRequested();
            DemandSame(expected, Validate(expected.Scope, s));
            commit();
            return true;
        });
    }

    private BranchStockMetadataGrant Capture(BranchSyncScope expected) =>
        workspace.WithCurrent(s => Validate(expected, s));

    private BranchStockMetadataGrant Validate(BranchSyncScope expected, BranchOperationScope s)
    {
        var user = staff.Current;
        if (user is null || !user.IsValidAt(clock.UtcNow) || user.TenantId != s.Branch.TenantId ||
            user.UserId != s.UserId || user.ActivationId != s.ActivationId || user.DeviceId != s.DeviceId ||
            !user.Permissions.Contains("inventory.status") || !s.Permissions.Contains("inventory.status") ||
            s.Revision is null || s.Branch.DatabaseInstanceId == Guid.Empty || s.Branch.AccessStamp == Guid.Empty ||
            !expected.Matches(new BranchSyncScope(s.Branch.TenantId, s.UserId, s.ActivationId,
                s.Branch.BranchId, s.Revision, s.Branch.AllowedLocationIds,
                user.Permissions.Contains("pos.sell") && s.Permissions.Contains("pos.sell"), s.Branch.AccessStamp)))
            throw Denied();
        return new BranchStockMetadataGrant(expected, s.Branch.DatabaseInstanceId, s.Branch.AccessStamp);
    }

    private static void DemandSame(BranchStockMetadataGrant expected, BranchStockMetadataGrant actual)
    {
        if (expected.DatabaseInstanceId != actual.DatabaseInstanceId ||
            expected.AuthorityGeneration != actual.AuthorityGeneration || !expected.Scope.Matches(actual.Scope))
            throw Denied();
    }

    private static void RequireStream(string stream)
    {
        if (stream != "stock_locations") throw Denied();
    }

    private static UnauthorizedAccessException Denied() =>
        new("The current branch does not authorize this operational metadata import.");
}
