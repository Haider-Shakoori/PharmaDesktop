namespace BusinessOS.Pharmacy.Application.Abstractions.Branches;

// Opaque pending row identity. LocalProductBatchId is an existing exact local ID,
// not a server mapping inferred from a medicine code or batch number.
public sealed record InventoryAdjustmentStagingBinding(
    string TenantId, string UserId, string ActivationId, string DeviceId, Guid DatabaseInstanceId,
    string BranchId, string StockLocationId, string LocalProductBatchId, string IdempotencyKey,
    string OriginalPayloadSha256, Guid AccessStamp);

public sealed record VerifiedInventoryAdjustmentStage(
    InventoryAdjustmentStagingBinding Binding, string Revision, DateTimeOffset TrustedStagedAt,
    DateTimeOffset GrantIssuedAt, DateTimeOffset GrantExpiresAt);

// Explicit connected-mode service. Called synchronously inside the same serialization
// fence as branch selection/revocation. DemandCurrent must independently verify the
// exact signed, branch-and-location-bound inventory.adjust grant and trusted time.
// Protect must use authenticated platform protection for all supplied metadata and
// corroborating historical grant evidence; never envelope raw session bearer tokens.
// No default implementation or production registration.
public interface IBranchInventoryAdjustmentStagingProtection
{
    VerifiedInventoryAdjustmentStage DemandCurrent(InventoryAdjustmentStagingBinding exact);
    byte[] Protect(VerifiedInventoryAdjustmentStage verified);
}
