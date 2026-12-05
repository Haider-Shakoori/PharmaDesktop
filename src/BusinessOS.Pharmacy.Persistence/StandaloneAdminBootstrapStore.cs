using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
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

        // Confirm the configured live path without opening the database.
        await using (var target = await contexts.CreateDbContextAsync(cancellationToken))
        {
            EnsureExactDatabase(target);
        }
        if (File.Exists(paths.DatabasePath) || Directory.Exists(paths.DatabasePath))
            throw new IOException("The existing pharmacy database cannot be used for initial setup.");
        if ((File.GetAttributes(paths.RootDirectory) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Standalone initialization requires an ordinary local directory.");

        // Prepare a complete SQLite database on the same filesystem. The live
        // filename is never created until both identity and credential commit.
        var stagingDirectory = Path.Combine(paths.RootDirectory, ".owner-bootstrap-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stagingDirectory);
        var stagedPath = Path.Combine(stagingDirectory, "setup.sqlite");
        var ownsStagedFile = false;
        try
        {
            await using (var reserved = new FileStream(stagedPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                ownsStagedFile = true;
                await reserved.FlushAsync(cancellationToken);
            }
            await WriteStagedDatabaseAsync(stagedPath, tenantId, protectForDatabase, cancellationToken);
            if (SidecarPaths(stagedPath).Any(path => File.Exists(path) || Directory.Exists(path)))
                throw new IOException("The prepared SQLite database still has auxiliary files.");

            // Ensure SQLite is closed and flush the single database file before
            // publishing it with an atomic, same-volume, no-overwrite rename.
            using (var staged = new FileStream(stagedPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                staged.Flush(flushToDisk: true);
            }
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(stagedPath, paths.DatabasePath, overwrite: false);
        }
        finally
        {
            if (ownsStagedFile)
                CleanOwnedStagingDirectory(stagingDirectory, stagedPath);
        }
    }

    private async Task WriteStagedDatabaseAsync(string stagedPath, string tenantId,
        Func<Guid, byte[]> protectForDatabase, CancellationToken cancellationToken)
    {
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = stagedPath, Mode = SqliteOpenMode.ReadWrite, Pooling = false, ForeignKeys = true,
        }.ToString();
        var options = new DbContextOptionsBuilder<PharmacyDbContext>().UseSqlite(connectionString).Options;
        await using var context = new PharmacyDbContext(options);
        await context.Database.MigrateAsync(cancellationToken);
        // A released file must not depend on unshipped WAL contents.
        await context.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=DELETE;", cancellationToken);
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

    private static string[] SidecarPaths(string path) =>
        [path + "-wal", path + "-shm", path + "-journal"];

    private static void CleanOwnedStagingDirectory(string directory, string stagedFile)
    {
        try
        {
            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
                return;
            foreach (var file in SidecarPaths(stagedFile).Append(stagedFile))
            {
                if (File.Exists(file) &&
                    (File.GetAttributes(file) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) == 0)
                    File.Delete(file);
            }

            // Deliberately nonrecursive, never delete files from other sessions.
            Directory.Delete(directory, recursive: false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // A locked staging file is safe to leave in this attempt's private
            // directory. It will never be discovered as a pharmacy database.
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
