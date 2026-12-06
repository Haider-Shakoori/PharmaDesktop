using System.Runtime.Versioning;
using BusinessOS.Pharmacy.Application.Abstractions.Branches;

namespace BusinessOS.Pharmacy.Licensing;

/// <summary>
/// Explicit bridge between the protected grant and scope-aware local read services.
/// Never register it as authority for a legacy host, mutator, or raw database path.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsBranchReadWorkspace(WindowsOfflineBranchGrantStore grants) : IBranchReadAuthority
{
    private readonly object _gate = new();
    private Session? _session;

    /// <summary>
    /// The local identity must come from verified pharmacy provisioning, not a
    /// caller-selected database. Each scoped query checks the database again.
    /// </summary>
    public void Start(string activationLease, string accessToken, Guid verifiedDatabaseInstanceId)
    {
        lock (_gate)
        {
            _session = null;
            if (verifiedDatabaseInstanceId == Guid.Empty)
                throw Denied();
            var grant = grants.ReadCurrent(activationLease, accessToken) ?? throw Denied();
            _session = new Session(activationLease, accessToken, verifiedDatabaseInstanceId, grant,
                grant.BranchIds.Count == 1 ? grant.BranchIds[0] : null);
        }
    }

    public void SelectBranch(string branchId)
    {
        lock (_gate)
        {
            var (session, grant) = ReadCurrent();
            if (!grant.BranchIds.Contains(branchId, StringComparer.Ordinal))
                throw Denied();
            if (session.SelectedBranch != branchId)
            {
                session.SelectedBranch = branchId;
                session.AccessStamp = Guid.NewGuid();
            }
        }
    }

    public BranchReadScope DemandCurrent(BranchReadResource resource)
    {
        lock (_gate)
        {
            var (session, grant) = ReadCurrent();
            if (session.SelectedBranch is not { } branch || !grant.BranchIds.Contains(branch, StringComparer.Ordinal)
                || !grant.Permissions.Contains(Permission(resource), StringComparer.Ordinal))
                throw Denied();

            var locations = grant.LocationBranches.Where(pair => pair.Value == branch)
                .Select(pair => pair.Key).ToHashSet(StringComparer.Ordinal);
            return new BranchReadScope(grant.TenantId, branch, session.DatabaseInstanceId, session.AccessStamp, locations);
        }
    }

    public void Close()
    {
        lock (_gate)
            _session = null;
    }

    private (Session Session, VerifiedOfflineBranchGrant Grant) ReadCurrent()
    {
        var session = _session ?? throw Denied();
        var grant = grants.ReadCurrent(session.ActivationLease, session.AccessToken) ?? throw Denied();
        if (grant.TenantId != session.TenantId || grant.UserId != session.UserId ||
            grant.ActivationId != session.ActivationId || grant.DeviceId != session.DeviceId ||
            grant.Revision != session.Revision || grant.IssuedAt != session.IssuedAt || grant.ExpiresAt != session.ExpiresAt)
        {
            _session = null;
            throw Denied();
        }

        return (session, grant);
    }

    private static string Permission(BranchReadResource resource) => resource switch
    {
        BranchReadResource.Inventory => "inventory.status",
        BranchReadResource.Sales => "reports.view",
        BranchReadResource.GoodsReceipts => "purchases.manage",
        BranchReadResource.Expenses => "accounting.manage",
        BranchReadResource.PostedLedger => "accounting.manage",
        _ => throw Denied(),
    };

    private static UnauthorizedAccessException Denied() =>
        new("Current branch authorization is required for this operation.");

    private sealed class Session(string activationLease, string accessToken, Guid databaseInstanceId,
        VerifiedOfflineBranchGrant grant, string? branch)
    {
        internal string ActivationLease { get; } = activationLease;
        internal string AccessToken { get; } = accessToken;
        internal Guid DatabaseInstanceId { get; } = databaseInstanceId;
        internal string TenantId { get; } = grant.TenantId;
        internal long UserId { get; } = grant.UserId;
        internal string ActivationId { get; } = grant.ActivationId;
        internal string DeviceId { get; } = grant.DeviceId;
        internal string Revision { get; } = grant.Revision;
        internal DateTimeOffset IssuedAt { get; } = grant.IssuedAt;
        internal DateTimeOffset ExpiresAt { get; } = grant.ExpiresAt;
        internal string? SelectedBranch { get; set; } = branch;
        internal Guid AccessStamp { get; set; } = Guid.NewGuid();
    }
}
