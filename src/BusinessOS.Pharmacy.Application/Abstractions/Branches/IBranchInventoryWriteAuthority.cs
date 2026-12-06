namespace BusinessOS.Pharmacy.Application.Abstractions.Branches;

public sealed record BranchInventoryWriteScope(string UserId, BranchReadScope Branch);

// Not registered by default. An implementation must share the same mutex
// as selection, sign-out, revocation and grant changes. CommitOpeningStock
// must revalidate the exact active signed permit, authorizing account and
// inventory.manage right while holding that mutex through the synchronous
// callback. Invoke once or throw; never defer or invoke after releasing it.
public interface IBranchInventoryWriteAuthority
{
    BranchInventoryWriteScope DemandOpeningStock();
    void CommitOpeningStock(BranchInventoryWriteScope expected, Action commit, CancellationToken ct);
}
