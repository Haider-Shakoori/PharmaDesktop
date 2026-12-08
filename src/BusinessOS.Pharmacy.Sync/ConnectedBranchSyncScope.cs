using BusinessOS.Pharmacy.Application.Abstractions.Authentication;
using BusinessOS.Pharmacy.Application.Abstractions.Branches;
using BusinessOS.Pharmacy.Application.Abstractions.Sync;
using BusinessOS.Pharmacy.Application.Abstractions.Time;

namespace BusinessOS.Pharmacy.Sync;

/// <summary>Derives a sync generation from the protected selected branch and live staff session.
/// No legacy scope or unrestricted transport fallback. The host must close the workspace on logout.
/// </summary>
public sealed class ConnectedBranchSyncScope(IBranchOperationAuthority workspace, IUserSessionService staff, IClock clock)
{
    public BranchSyncScope Capture() => workspace.WithCurrent(s =>
    {
        var user = staff.Current;
        if (user is null || !user.IsValidAt(clock.UtcNow) || user.TenantId != s.Branch.TenantId ||
            user.UserId != s.UserId || user.ActivationId != s.ActivationId || user.DeviceId != s.DeviceId ||
            s.Branch.AccessStamp == Guid.Empty || s.Branch.DatabaseInstanceId == Guid.Empty || s.Revision is null)
            throw new CloudSyncAuthorizationException("Current protected branch authorization is required.");
        return new BranchSyncScope(s.Branch.TenantId, s.UserId, s.ActivationId, s.Branch.BranchId,
            s.Revision, s.Branch.AllowedLocationIds,
            s.Permissions.Contains("pos.sell") && user.Permissions.Contains("pos.sell"), s.Branch.AccessStamp);
    });

    public Task<BranchSyncScope?> ReadAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult<BranchSyncScope?>(Capture());
    }
}
