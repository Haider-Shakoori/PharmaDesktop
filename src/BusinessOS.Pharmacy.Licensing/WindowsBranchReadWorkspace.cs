using System.Collections.Frozen;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Runtime.Versioning;
using BusinessOS.Pharmacy.Application.Abstractions.Branches;

namespace BusinessOS.Pharmacy.Licensing;

/// <summary>
/// Explicit bridge between the protected grant and scope-aware local read services.
/// Never register it as authority for a legacy host, mutator, or raw database path.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsBranchReadWorkspace(WindowsOfflineBranchGrantStore grants) : IBranchReadAuthority, IBranchOperationAuthority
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
            _session.SelectedLocation = SingleLocation(grant, _session.SelectedBranch);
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
                session.SelectedLocation = SingleLocation(grant, branchId);
                session.AccessStamp = Guid.NewGuid();
            }
        }
    }

    public void SelectLocation(string locationId)
    {
        lock (_gate)
        {
            var (session, grant) = ReadCurrent();
            if (session.SelectedBranch is not { } branch ||
                !grant.LocationBranches.TryGetValue(locationId, out var owner) || owner != branch)
                throw Denied();
            if (session.SelectedLocation != locationId)
            {
                session.SelectedLocation = locationId;
                session.AccessStamp = Guid.NewGuid();
            }
        }
    }

    public BranchReadScope DemandCurrent(BranchReadResource resource) =>
        WithCurrent(scope => scope.Permissions.Contains(Permission(resource)) ? scope.Branch : throw Denied());

    public T WithCurrent<T>(Func<BranchOperationScope, T> operation)
    {
        ArgumentNullException.ThrowIfNull(operation);
        lock (_gate)
        {
            var (session, grant) = ReadCurrent();
            if (session.SelectedBranch is not { } branch || !grant.BranchIds.Contains(branch, StringComparer.Ordinal))
                throw Denied();
            var locations = grant.LocationBranches.Where(pair => pair.Value == branch)
                .Select(pair => pair.Key).ToFrozenSet(StringComparer.Ordinal);
            if (session.SelectedLocation is { } location && !locations.Contains(location))
                throw Denied();
            return operation(new BranchOperationScope(
                new BranchReadScope(grant.TenantId, branch, session.DatabaseInstanceId, session.AccessStamp, locations),
                grant.UserId.ToString(CultureInfo.InvariantCulture), grant.ActivationId, grant.DeviceId,
                session.SelectedLocation, grant.Permissions.ToFrozenSet(StringComparer.Ordinal)) { Revision = grant.Revision, SessionBinding = session.SessionBinding });
        }
    }

    private static string? SingleLocation(VerifiedOfflineBranchGrant grant, string? branch)
    {
        var locations = grant.LocationBranches.Where(pair => pair.Value == branch).Select(pair => pair.Key).Take(2).ToArray();
        return locations.Length == 1 ? locations[0] : null;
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
        internal string SessionBinding { get; } = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(accessToken)));
        internal Guid DatabaseInstanceId { get; } = databaseInstanceId;
        internal string TenantId { get; } = grant.TenantId;
        internal long UserId { get; } = grant.UserId;
        internal string ActivationId { get; } = grant.ActivationId;
        internal string DeviceId { get; } = grant.DeviceId;
        internal string Revision { get; } = grant.Revision;
        internal DateTimeOffset IssuedAt { get; } = grant.IssuedAt;
        internal DateTimeOffset ExpiresAt { get; } = grant.ExpiresAt;
        internal string? SelectedBranch { get; set; } = branch;
        internal string? SelectedLocation { get; set; }
        internal Guid AccessStamp { get; set; } = Guid.NewGuid();
    }
}
