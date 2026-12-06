using BusinessOS.Pharmacy.Application.Abstractions.Authentication;
using BusinessOS.Pharmacy.Application.Abstractions.Inventory;
using BusinessOS.Pharmacy.Application.Abstractions.Time;
using BusinessOS.Pharmacy.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

namespace BusinessOS.Pharmacy.Persistence;

public sealed class StandaloneBranchService(IDbContextFactory<PharmacyDbContext> contexts,
    IPermissionAuthorizer permissions, IClock clock) : IStandaloneBranchService
{
    public async Task<StandaloneBranchUsage> ReadAsync(CancellationToken ct = default)
    {
        permissions.Demand("settings.manage");
        await using var context = await contexts.CreateDbContextAsync(ct);
        var guard = context.StandaloneWriteGuard ?? throw new InvalidOperationException("A licensed standalone installation is required.");
        var branches = await context.Set<BranchEntity>().AsNoTracking()
            .OrderByDescending(x => x.IsDefault).ThenBy(x => x.Name)
            .Select(x => new BranchReferenceItem(x.Id, x.Code, x.Name, x.IsDefault, x.IsActive)).ToListAsync(ct);
        try { return new(branches, guard.BranchLimit, true); }
        catch (InvalidOperationException) { return new(branches, 0, false); }
    }

    public async Task CreateAsync(string code, string name, CancellationToken ct = default)
    {
        permissions.Demand("settings.manage");
        code = code.Trim().ToUpperInvariant();
        name = name.Trim();
        if (code.Length is < 1 or > 60 || code == "MAIN" ||
            !code.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') ||
            name.Length is < 1 or > 160 || name.Any(char.IsControl))
            throw new ArgumentException("Enter a valid unique branch code and name.");
        await using var context = await contexts.CreateDbContextAsync(ct);
        var guard = context.StandaloneWriteGuard ?? throw new InvalidOperationException("A licensed standalone installation is required.");
        await using var transaction = await InventoryWriteTransaction.BeginAsync(context, ct);
        if (await context.Set<BranchEntity>().AnyAsync(x => x.Code == code, ct))
            throw new InvalidOperationException("That branch code already exists.");
        if (await context.Set<BranchEntity>().CountAsync(x => x.IsActive, ct) >= guard.BranchLimit)
            throw new InvalidOperationException("The active branch allocation is exhausted.");
        var now = clock.UtcNow;
        var branch = new BranchEntity { Id = Guid.CreateVersion7().ToString(), Code = code,
            Name = name, IsActive = true, CreatedAt = now, UpdatedAt = now };
        context.Add(branch);
        context.Add(new StockLocationEntity { Id = Guid.CreateVersion7().ToString(), BranchId = branch.Id,
            Code = "MAIN", Name = name, Kind = "store", IsDefault = false, IsActive = true,
            CreatedAt = now, UpdatedAt = now });
        await context.SaveChangesAsync(ct);
        await InventoryWriteTransaction.CommitAsync(context, transaction, ct);
    }

    public async Task SetActiveAsync(string id, bool active, CancellationToken ct = default)
    {
        permissions.Demand("settings.manage");
        await using var context = await contexts.CreateDbContextAsync(ct);
        var guard = context.StandaloneWriteGuard ?? throw new InvalidOperationException("A licensed standalone installation is required.");
        await using var transaction = await InventoryWriteTransaction.BeginAsync(context, ct);
        var branch = await context.Set<BranchEntity>().SingleOrDefaultAsync(x => x.Id == id, ct)
            ?? throw new InvalidOperationException("The branch does not exist.");
        if (branch.IsActive == active) return;
        if (!active)
        {
            if (branch.IsDefault || branch.Code == "MAIN")
                throw new InvalidOperationException("The main pharmacy branch cannot be deactivated.");
            // Do not strand inventory or alter historic records. Operational
            // workflows must reconcile all stock before releasing a branch slot.
            if (await context.Set<ProductBatchEntity>().AnyAsync(x => x.BranchId == id && x.AvailableQuantity != 0, ct))
                throw new InvalidOperationException("Reconcile or transfer branch stock before deactivation.");
        }
        else if (await context.Set<BranchEntity>().CountAsync(x => x.IsActive, ct) >= guard.BranchLimit)
        {
            throw new InvalidOperationException("The active branch allocation is exhausted.");
        }
        branch.IsActive = active;
        branch.UpdatedAt = clock.UtcNow;
        // The standalone manager creates exactly one stock location per branch.
        // Do not silently reactivate additional historic inactive locations.
        var locations = await context.Set<StockLocationEntity>().Where(x => x.BranchId == id).ToListAsync(ct);
        foreach (var location in locations)
        {
            if (!active || location.Code == "MAIN") { location.IsActive = active; location.UpdatedAt = clock.UtcNow; }
        }
        await context.SaveChangesAsync(ct);
        await InventoryWriteTransaction.CommitAsync(context, transaction, ct);
    }
}
