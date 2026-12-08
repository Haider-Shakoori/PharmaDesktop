using BusinessOS.Pharmacy.Application.Abstractions.Authentication;
using BusinessOS.Pharmacy.Application.Abstractions.Branches;
using BusinessOS.Pharmacy.Persistence.Branches;
using Microsoft.EntityFrameworkCore;

namespace BusinessOS.Pharmacy.Persistence;

/// <summary>Explicit scoped composition, not a registration in the legacy tenant-wide host.
/// Only read services are exposed until the scoped outbox and write lifecycle are integrated.
/// Every query verifies the protected database identity and current grant/staff permission.
/// </summary>
public sealed class ConnectedBranchReadServices
{
    public ConnectedBranchReadServices(IDbContextFactory<PharmacyDbContext> verifiedDatabase,
        IBranchOperationAuthority protectedWorkspace, IUserSessionService authenticatedStaff)
    {
        ArgumentNullException.ThrowIfNull(verifiedDatabase);
        ArgumentNullException.ThrowIfNull(protectedWorkspace);
        ArgumentNullException.ThrowIfNull(authenticatedStaff);
        Queries = new BranchOperationalQueries(verifiedDatabase,
            new ConnectedBranchTransactionAuthority(protectedWorkspace, authenticatedStaff));
    }

    public IBranchOperationalQueries Queries { get; }
}
