using BusinessOS.Pharmacy.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

namespace BusinessOS.Pharmacy.Persistence.Branches;

/// <summary>Reads an existing identity without initializing, migrating or seeding the database.</summary>
public static class VerifiedBranchDatabaseReader
{
    public static async Task<Guid> ReadExistingAsync(IDbContextFactory<PharmacyDbContext> database,
        string tenantId, CancellationToken ct = default)
    {
        await using var db = await database.CreateDbContextAsync(ct);
        var identity = await db.Set<LocalDatabaseIdentityEntity>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == 1 && x.TenantId == tenantId, ct);
        return identity is not null && identity.DatabaseInstanceId != Guid.Empty
            ? identity.DatabaseInstanceId : throw new UnauthorizedAccessException("The existing pharmacy database identity does not match.");
    }
}
