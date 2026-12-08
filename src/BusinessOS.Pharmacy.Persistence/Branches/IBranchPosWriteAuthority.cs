namespace BusinessOS.Pharmacy.Persistence;

/// <summary>Verified, short-lived connected branch authority. Unregistered by default.</summary>
public interface IBranchPosWriteAuthority
{
    // Must verify live session, activation and grant, selected branch and pos.sell.
    BranchPosWriteScope DemandCurrentPos();

    // Must revalidate the exact scope and serialize the callback with branch
    // switches and session/grant changes. Never invoke the callback after denial.
    void CommitPos(BranchPosWriteScope expected, Action commit, CancellationToken ct);
}

public sealed record BranchPosWriteScope(string TenantId, string UserId, string ActivationId,
    string DeviceId, string BranchId, Guid DatabaseInstanceId, Guid AccessStamp,
    IReadOnlySet<string> AllowedLocationIds);
