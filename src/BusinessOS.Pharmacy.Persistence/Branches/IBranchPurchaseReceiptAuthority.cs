namespace BusinessOS.Pharmacy.Persistence;

/// <summary>Verified connected receipt scope. Deliberately unregistered by default.</summary>
public interface IBranchPurchaseReceiptAuthority
{
    // Validate the live activation, signed branch grant, active session, branch and
    // its explicitly selected stock location. Never infer the location from a default.
    BranchPurchaseReceiptScope DemandCurrentPurchase();

    // Revalidate exactly this scope and serialize the callback with scope and session changes.
    // Implementations must support DemandCurrentPurchase within the callback.
    void CommitPurchase(BranchPurchaseReceiptScope expected, Action commit, CancellationToken ct);
}

public sealed record BranchPurchaseReceiptScope(string TenantId, string UserId, string ActivationId,
    string DeviceId, string BranchId, string StockLocationId, Guid DatabaseInstanceId, Guid AccessStamp);
