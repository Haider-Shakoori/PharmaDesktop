namespace BusinessOS.Pharmacy.Persistence;

/// <summary>Connected expense authority. Unregistered by default.</summary>
public interface IBranchExpenseAuthority
{
    // Validate the live activation, signed accounting.manage branch grant,
    // authenticated actor, and explicit selected branch and location.
    BranchExpenseScope DemandCurrentExpenseScope();

    // Serialize the commit callback with scope/session changes and support
    // reentrant DemandCurrentExpenseScope while the authority lock is held.
    void CommitExpense(BranchExpenseScope expected, Action commit, CancellationToken ct);
}

public sealed record BranchExpenseScope(string TenantId, string UserId, string ActivationId,
    string DeviceId, string BranchId, string StockLocationId, Guid DatabaseInstanceId, Guid AccessStamp);
