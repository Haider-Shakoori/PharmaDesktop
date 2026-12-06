namespace BusinessOS.Pharmacy.Application.Abstractions.Inventory;

public sealed record StandaloneBranchUsage(IReadOnlyList<BranchReferenceItem> Branches, int Limit, bool CanChange);

public interface IStandaloneBranchService
{
    Task<StandaloneBranchUsage> ReadAsync(CancellationToken ct = default);
    Task CreateAsync(string code, string name, CancellationToken ct = default);
    Task SetActiveAsync(string id, bool active, CancellationToken ct = default);
}
