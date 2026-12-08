using BusinessOS.Pharmacy.Application.Abstractions.Authentication;
using BusinessOS.Pharmacy.Application.Abstractions.Inventory;
using BusinessOS.Pharmacy.Application.Abstractions.Time;
using BusinessOS.Pharmacy.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

namespace BusinessOS.Pharmacy.Persistence;

/// <summary>Existing standalone branch catalog is read-only. Branch administration belongs to the web app.</summary>
public sealed class StandaloneBranchService : IStandaloneBranchService
{
    private readonly IDbContextFactory<PharmacyDbContext> _contexts;
    private readonly IPermissionAuthorizer _permissions;

    // Retain the constructor contract for existing dependency injection and callers.
    public StandaloneBranchService(IDbContextFactory<PharmacyDbContext> contexts,
        IPermissionAuthorizer permissions, IClock clock)
    {
        _contexts = contexts;
        _permissions = permissions;
    }

    public async Task<StandaloneBranchUsage> ReadAsync(CancellationToken ct = default)
    {
        _permissions.Demand("settings.manage");
        await using var context = await _contexts.CreateDbContextAsync(ct);
        var guard = context.StandaloneWriteGuard ?? throw new InvalidOperationException("A licensed standalone installation is required.");
        var branches = await context.Set<BranchEntity>().AsNoTracking()
            .OrderByDescending(x => x.IsDefault).ThenBy(x => x.Name)
            .Select(x => new BranchReferenceItem(x.Id, x.Code, x.Name, x.IsDefault, x.IsActive)).ToListAsync(ct);
        try { return new(branches, guard.BranchLimit, false); }
        catch (InvalidOperationException) { return new(branches, 0, false); }
    }

    // Refuse old callers before opening a database or changing stock/assignments.
    public Task CreateAsync(string code, string name, CancellationToken ct = default) =>
        Task.FromException(new InvalidOperationException("Branches must be created in the Darmaltoon web app."));

    public Task SetActiveAsync(string id, bool active, CancellationToken ct = default) =>
        Task.FromException(new InvalidOperationException("Branch activation must be managed in the Darmaltoon web app."));
}
