namespace BusinessOS.Pharmacy.Application.Abstractions.Branches;

public enum BranchInventoryWriteOperation { OpeningStock, Adjustment, BatchStatus }

public sealed record BranchInventoryWriteScope(string UserId, BranchReadScope Branch);

// Not registered by default. An implementation must share the same mutex as
// selection, sign-out, revocation and grant changes. DemandCurrent and Commit
// must revalidate the exact signed scope/account and the applicable permission
// (inventory.manage, inventory.adjust, or inventory.status respectively).
// Commit holds the mutex through the synchronous callback. DemandCurrent must
// be callable under that mutex. Invoke the callback once or throw; never defer.
public interface IBranchInventoryWriteAuthority
{
    BranchInventoryWriteScope DemandCurrent(BranchInventoryWriteOperation operation);
    void Commit(BranchInventoryWriteOperation operation, BranchInventoryWriteScope expected, Action commit, CancellationToken ct);
}
