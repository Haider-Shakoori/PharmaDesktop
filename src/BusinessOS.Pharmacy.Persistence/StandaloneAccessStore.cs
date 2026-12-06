using BusinessOS.Pharmacy.Application.Abstractions.Persistence;
using BusinessOS.Pharmacy.Application.Abstractions.Time;
using BusinessOS.Pharmacy.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

namespace BusinessOS.Pharmacy.Persistence;

public sealed class StandaloneAccessStore(IDbContextFactory<PharmacyDbContext> factory, IClock clock) : IStandaloneAccessStore
{
    public const string Prefix = "standalone.access.credential.v2.";

    public async Task<IReadOnlyList<ProtectedAccessRecord>> ReadAsync(string tenantId, Guid databaseId, CancellationToken ct = default)
    {
        await using var context = await factory.CreateDbContextAsync(ct);
        await RequireIdentity(context, tenantId, databaseId, ct);
        return await context.Set<LocalSettingEntity>().AsNoTracking().Where(x => x.Key.StartsWith(Prefix))
            .OrderBy(x => x.Key).Select(x => new ProtectedAccessRecord(x.Key, x.Value!)).ToListAsync(ct);
    }

    public async Task<IReadOnlyList<ProtectedAccessRecord>> ChangeAsync(string tenantId, Guid databaseId,
        Func<IReadOnlyList<ProtectedAccessRecord>, IReadOnlyList<ProtectedAccessRecord>> change,
        Action validateCurrentPolicy, CancellationToken ct = default)
    {
        await using var context = await factory.CreateDbContextAsync(ct);
        var guard = context.StandaloneWriteGuard ?? throw new InvalidOperationException("Standalone write authority is required.");
        await using var tx = await InventoryWriteTransaction.BeginAsync(context, ct);
        await RequireIdentity(context, tenantId, databaseId, ct);
        var existing = await context.Set<LocalSettingEntity>().Where(x => x.Key.StartsWith(Prefix)).ToListAsync(ct);
        var before = existing.Select(x => new ProtectedAccessRecord(x.Key, x.Value!)).ToArray();
        var next = change(before);
        var byKey = next.ToDictionary(x => x.Key, StringComparer.Ordinal);
        if (existing.Any(x => !byKey.ContainsKey(x.Key)) ||
            next.Any(x => !x.Key.StartsWith(Prefix, StringComparison.Ordinal) || x.Key.Length > 160 ||
                x.Envelope is not { Length: > 0 and <= 4000 }))
            throw new InvalidOperationException("Invalid protected local access change.");
        var now = clock.UtcNow;
        foreach (var value in next)
        {
            var row = existing.SingleOrDefault(x => x.Key == value.Key);
            if (row is null) context.Add(new LocalSettingEntity { Key = value.Key, Value = value.Envelope, UpdatedAt = now });
            else if (row.Value != value.Envelope) { row.Value = value.Envelope; row.UpdatedAt = now; }
        }
        await context.SaveChangesAsync(ct);
        guard.Commit(() => { validateCurrentPolicy(); tx.Commit(); }, ct);
        return next;
    }

    private static async Task RequireIdentity(PharmacyDbContext context, string tenantId, Guid databaseId, CancellationToken ct)
    {
        if (context.StandaloneWriteGuard is null ||
            !await context.Set<LocalDatabaseIdentityEntity>().AsNoTracking().AnyAsync(x =>
                x.Id == 1 && x.TenantId == tenantId && x.DatabaseInstanceId == databaseId, ct) ||
            !await context.Set<LocalSettingEntity>().AsNoTracking().AnyAsync(x => x.Key == StandaloneAdminBootstrapStore.RecordKey, ct))
            throw new InvalidOperationException("Confirmed standalone database identity is required.");
    }
}
