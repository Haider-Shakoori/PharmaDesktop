using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using BusinessOS.Pharmacy.Application.Abstractions.Licensing;

namespace BusinessOS.Pharmacy.Persistence;

public sealed class PharmacyDbContext(DbContextOptions<PharmacyDbContext> options) : DbContext(options)
{
    internal IStandaloneWriteGuard? StandaloneWriteGuard => options.FindExtension<CoreOptionsExtension>()?.Interceptors?
        .OfType<StandaloneMutationInterceptor>().SingleOrDefault()?.Guard;

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(PharmacyDbContext).Assembly);
        base.OnModelCreating(modelBuilder);
    }
}
