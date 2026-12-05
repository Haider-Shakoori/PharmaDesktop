using System.Security.Cryptography;
using BusinessOS.Pharmacy.Application.Abstractions.Persistence;
using BusinessOS.Pharmacy.Application.Abstractions.Storage;
using BusinessOS.Pharmacy.Application.Abstractions.Time;
using BusinessOS.Pharmacy.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

namespace BusinessOS.Pharmacy.Persistence;

/// <summary>Isolated bootstrap component; not registered in the normal host.</summary>
public sealed class StandaloneAdminBootstrapStore(
    IApplicationPaths paths, IDbContextFactory<PharmacyDbContext> contexts, IClock clock) : IStandaloneAdminBootstrapStore
{
    internal const string RecordKey = "standalone.admin.credential.v1";
    private const int MaxEnvelopeBytes = 3000;

    public async Task InitializeNewDatabaseAsync(
        string tenantId, Func<Guid, byte[]> protectForDatabase, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        if (tenantId.Length > 64) throw new ArgumentOutOfRangeException(nameof(tenantId));
        ArgumentNullException.ThrowIfNull(protectForDatabase);
        cancellationToken.ThrowIfCancellationRequested();

        await using var context = await contexts.CreateDbContextAsync(cancellationToken);
        EnsureExactDatabase(context);
        // O_EXCL/CreateNew is the boundary. Never open or initialize an
        // existing database, even if it has no users or appears empty.
        if ((File.GetAttributes(paths.RootDirectory) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Standalone initialization requires an ordinary local directory.");

        await using (var reserved = new FileStream(paths.DatabasePath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            await reserved.FlushAsync(cancellationToken);
        }

        await context.Database.MigrateAsync(cancellationToken);
        await using var transaction = await InventoryWriteTransaction.BeginAsync(context, cancellationToken);
        if (await context.Set<LocalDatabaseIdentityEntity>().AnyAsync(cancellationToken) ||
            await context.Set<LocalLanUserCredentialEntity>().AnyAsync(cancellationToken) ||
            await context.Set<LocalSettingEntity>().AnyAsync(x => x.Key == RecordKey, cancellationToken))
            throw new InvalidOperationException("An existing local pharmacy administrator or identity cannot be replaced.");

        var databaseId = Guid.NewGuid();
        var now = clock.UtcNow;
        var envelope = protectForDatabase(databaseId);
        try
        {
            if (envelope.Length is <= 0 or > MaxEnvelopeBytes)
                throw new CryptographicException("The protected administrator record is invalid.");

            context.Add(new LocalDatabaseIdentityEntity
            {
                Id = 1, TenantId = tenantId, DatabaseInstanceId = databaseId, CreatedAt = now, LastOpenedAt = now,
            });
            context.Add(new LocalSettingEntity
            {
                Key = RecordKey, Value = Convert.ToBase64String(envelope), UpdatedAt = now,
            });
            await context.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(envelope);
        }
    }

    public async Task<ProtectedStandaloneAdminRecord?> ReadAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        if (!File.Exists(paths.DatabasePath) ||
            (File.GetAttributes(paths.DatabasePath) & FileAttributes.ReparsePoint) != 0)
            return null;

        await using var context = await contexts.CreateDbContextAsync(cancellationToken);
        EnsureExactDatabase(context);
        // One SQL snapshot binds the protected record to its physical pharmacy identity.
        var result = await (
            from identity in context.Set<LocalDatabaseIdentityEntity>().AsNoTracking()
            from setting in context.Set<LocalSettingEntity>().AsNoTracking()
            where identity.Id == 1 && identity.TenantId == tenantId && setting.Key == RecordKey
            select new { identity.DatabaseInstanceId, identity.TenantId, setting.Value })
            .SingleOrDefaultAsync(cancellationToken);
        if (result?.Value is not { Length: > 0 and <= MaxEnvelopeBytes * 4 / 3 })
            return null;
        try
        {
            return new ProtectedStandaloneAdminRecord(result.DatabaseInstanceId, result.TenantId, Convert.FromBase64String(result.Value));
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private void EnsureExactDatabase(PharmacyDbContext context)
    {
        var actual = Path.GetFullPath(context.Database.GetDbConnection().DataSource);
        var expected = Path.GetFullPath(paths.DatabasePath);
        if (!string.Equals(actual, expected, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new InvalidOperationException("The standalone initializer is not using its assigned database.");
    }
}
