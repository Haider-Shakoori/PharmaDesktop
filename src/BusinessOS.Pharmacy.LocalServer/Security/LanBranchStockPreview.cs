using BusinessOS.Pharmacy.Application.Abstractions.Branches;
using BusinessOS.Pharmacy.Application.Abstractions.Networking;
using BusinessOS.Pharmacy.Application.Abstractions.Persistence;
using BusinessOS.Pharmacy.Licensing;
using BusinessOS.Pharmacy.Persistence;
using BusinessOS.Pharmacy.Persistence.Branches;
using Microsoft.EntityFrameworkCore;

namespace BusinessOS.Pharmacy.LocalServer.Security;

internal sealed record LanBranchStockAuthority(DesktopBranchInventoryAccess Access, object SessionStamp);
internal sealed record LanBranchStockRead(string BranchId, string Revision, IReadOnlyList<BranchStockRow> Rows);

/// <summary>Fresh cloud authority before and after a bounded, snapshot-isolated read of the host's database.</summary>
internal sealed class LanBranchStockPreview(IDbContextFactory<PharmacyDbContext> factory)
{
    internal async Task<LanBranchStockRead> ReadAsync(LocalLanSessionPrincipal local, string? branch, string? revision,
        LocalDatabaseIdentity database, string leaseActivation, string leaseDevice,
        Func<CancellationToken, Task<LanBranchStockAuthority>> refreshCloud,
        Func<CancellationToken, Task<bool>> authenticateLocal, Func<object, bool> sessionCurrent, Func<bool> hostPermits, CancellationToken ct)
    {
        if (!ValidBranch(branch) || !ValidRevision(revision) || database.DatabaseInstanceId == Guid.Empty ||
            database.TenantId != local.TenantId || !local.Permissions.Contains("inventory.status") ||
            !hostPermits() || !await authenticateLocal(ct))
            throw Denied();

        var before = await refreshCloud(ct);
        var locations = Demand(before, branch!, revision!, local, leaseActivation, leaseDevice);
        if (!hostPermits()) throw Denied();

        var scope = new BranchReadScope(database.TenantId, branch!, database.DatabaseInstanceId, Guid.NewGuid(), locations);
        var rows = await new BranchOperationalQueries(factory, new Authority(scope, hostPermits)).ListStockAsync(100, ct);

        // No results can escape if the catalog's live permission, revision,
        // location assignment or authenticated local registration changed while reading.
        var after = await refreshCloud(ct);
        if (!ReferenceEquals(before.SessionStamp, after.SessionStamp) ||
            !locations.SetEquals(Demand(after, branch!, revision!, local, leaseActivation, leaseDevice)) ||
            !await authenticateLocal(ct) || !sessionCurrent(after.SessionStamp) || !hostPermits())
            throw Denied();

        ct.ThrowIfCancellationRequested();
        return new LanBranchStockRead(branch!, revision!, rows);
    }

    private static HashSet<string> Demand(LanBranchStockAuthority scope, string branch, string revision,
        LocalLanSessionPrincipal local, string leaseActivation, string leaseDevice)
    {
        var access = scope.Access;
        var catalog = access.Catalog;
        if (!access.CanReadInventory || access.ActivationId != leaseActivation || access.DeviceId != leaseDevice ||
            catalog.TenantId != local.TenantId || catalog.UserId != local.UserId ||
            catalog.Revision != revision || !catalog.Branches.Any(choice => choice.Id == branch))
            throw Denied();

        var locations = catalog.Locations.Where(item => item.BranchId == branch)
            .Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
        if (locations.Count == 0) throw Denied();
        return locations;
    }

    internal static bool ValidBranch(string? id) =>
        id is { Length: > 0 and <= 128 } && id.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '_' or '-' or '.');

    internal static bool ValidRevision(string? revision) =>
        revision is { Length: 64 } && revision.All(ch => ch is >= 'a' and <= 'f' or >= '0' and <= '9');

    private static UnauthorizedAccessException Denied() =>
        new("An active terminal, current branch revision and current inventory permission are required.");

    private sealed class Authority(BranchReadScope scope, Func<bool> hostPermits) : IBranchReadAuthority
    {
        public BranchReadScope DemandCurrent(BranchReadResource resource) =>
            resource == BranchReadResource.Inventory && hostPermits() ? scope : throw Denied();
    }
}
