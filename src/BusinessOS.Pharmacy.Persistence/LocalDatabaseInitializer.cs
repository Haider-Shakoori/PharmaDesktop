using System.Text.Json;
using BusinessOS.Pharmacy.Application.Abstractions.Persistence;
using BusinessOS.Pharmacy.Application.Abstractions.Time;
using BusinessOS.Pharmacy.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

namespace BusinessOS.Pharmacy.Persistence;

public sealed class LocalDatabaseInitializer : ILocalDatabaseInitializer, IStandalonePharmacyProfile
{
    internal const string ProfileKey = "standalone.display.profile.v1";

    private readonly IDbContextFactory<PharmacyDbContext> _contextFactory;
    private readonly IClock _clock;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public LocalDatabaseInitializer(
        IDbContextFactory<PharmacyDbContext> contextFactory,
        IClock clock)
    {
        _contextFactory = contextFactory;
        _clock = clock;
    }

    public Task<LocalDatabaseIdentity> InitializeAsync(
        string tenantId,
        CancellationToken cancellationToken = default) =>
        InitializeCoreAsync(tenantId, null, cancellationToken);

    public Task<LocalDatabaseIdentity> InitializeWithProfileAsync(
        string tenantId, string? displayName, CancellationToken cancellationToken = default) =>
        InitializeCoreAsync(tenantId, StandalonePharmacyName.Normalize(displayName), cancellationToken);

    private async Task<LocalDatabaseIdentity> InitializeCoreAsync(
        string tenantId, string? displayName, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);

        if (tenantId.Length > 64)
        {
            throw new ArgumentOutOfRangeException(nameof(tenantId));
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);

            if (context.StandaloneWriteGuard is null &&
                StandaloneDatabaseBoundary.RequiresIsolatedHost(context.Database.GetDbConnection().DataSource))
                throw new InvalidOperationException("This database requires the isolated standalone host.");

            await context.Database.MigrateAsync(cancellationToken);
            await context.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;", cancellationToken);
            await context.Database.ExecuteSqlRawAsync("PRAGMA wal_autocheckpoint=1000;", cancellationToken);
            await context.Database.ExecuteSqlRawAsync("PRAGMA journal_size_limit=67108864;", cancellationToken);
            await context.Database.ExecuteSqlRawAsync("PRAGMA optimize;", cancellationToken);

            // Serialize first creation. The identity and optional profile are
            // committed together, never by updating an existing tenant identity.
            await using var bootstrap = displayName is null
                ? null
                : await InventoryWriteTransaction.BeginAsync(context, cancellationToken);
            var identity = await context.Set<LocalDatabaseIdentityEntity>()
                .SingleOrDefaultAsync(cancellationToken);

            var now = _clock.UtcNow;

            if (identity is null)
            {
                identity = new LocalDatabaseIdentityEntity
                {
                    Id = 1,
                    DatabaseInstanceId = Guid.NewGuid(),
                    TenantId = tenantId,
                    CreatedAt = now,
                    LastOpenedAt = now,
                };

                context.Add(identity);
                if (displayName is not null &&
                    !await context.Set<LocalSettingEntity>().AnyAsync(x => x.Key == ProfileKey, cancellationToken))
                {
                    context.Add(new LocalSettingEntity
                    {
                        Key = ProfileKey,
                        Value = JsonSerializer.Serialize(new Profile(identity.DatabaseInstanceId, tenantId, displayName)),
                        UpdatedAt = now,
                    });
                }
                await context.SaveChangesAsync(cancellationToken);
            }
            else
            {
                if (!string.Equals(identity.TenantId, tenantId, StringComparison.Ordinal))
                {
                    throw new LocalDatabaseTenantMismatchException(identity.TenantId, tenantId);
                }

                identity.LastOpenedAt = now;
                await context.SaveChangesAsync(cancellationToken);
            }

            if (bootstrap is not null)
                await InventoryWriteTransaction.CommitAsync(context, bootstrap, cancellationToken);
            return new LocalDatabaseIdentity(
                identity.DatabaseInstanceId,
                identity.TenantId,
                identity.CreatedAt,
                identity.LastOpenedAt);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<string?> GetDisplayNameAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var identity = await context.Set<LocalDatabaseIdentityEntity>().AsNoTracking().SingleOrDefaultAsync(cancellationToken);
        if (identity is null || !string.Equals(identity.TenantId, tenantId, StringComparison.Ordinal))
            return null;

        var value = await context.Set<LocalSettingEntity>()
            .Where(x => x.Key == ProfileKey)
            .Select(x => x.Value)
            .SingleOrDefaultAsync(cancellationToken);
        if (value is null) return null;

        try
        {
            var profile = JsonSerializer.Deserialize<Profile>(value);
            if (profile is null || profile.DatabaseInstanceId != identity.DatabaseInstanceId ||
                !string.Equals(profile.TenantId, tenantId, StringComparison.Ordinal))
                return null;

            return StandalonePharmacyName.Normalize(profile.Name);
        }
        catch (Exception error) when (error is JsonException or ArgumentException)
        {
            return null;
        }
    }

    private sealed record Profile(Guid DatabaseInstanceId, string TenantId, string Name);
}
