using System.Collections.Frozen;
using System.Globalization;
using BusinessOS.Pharmacy.Application.Abstractions.Branches;
using BusinessOS.Pharmacy.Application.Abstractions.Time;
using BusinessOS.Pharmacy.Domain.Authentication;
using BusinessOS.Pharmacy.Licensing;

namespace BusinessOS.Pharmacy.Sync;

// One serialized authority for connected adjustments only. Host callers must clear on logout,
// license denial, database changes, or authoritative refresh failure before accepting other work.
public sealed class ConnectedBranchAdjustmentAuthority(
    ISignedDesktopSessionVerifier sessions, DesktopOfflineBranchGrantVerifier grants, IClock clock,
    Func<Guid> currentVerifiedDatabase) :
    IBranchInventoryAdjustmentAuthority, IBranchInventoryWriteAuthority, IBranchAdjustmentStagingWitnessSource
{
    private readonly object _gate = new();
    private Snapshot? _snapshot;
    private DateTimeOffset _highWater;

    public void Clear()
    {
        lock (_gate) _snapshot = null;
    }

    public void Select(string branchId, string signedGrant, string activationLease, string accessToken)
    {
        lock (_gate)
        {
            // A failed branch switch or refresh must not leave the previous scope active.
            _snapshot = null;
            var now = TrustedNow();
            var session = sessions.Verify(accessToken);
            var grant = grants.Verify(signedGrant, activationLease, accessToken, now);
            var database = currentVerifiedDatabase();
            var locations = grant.LocationBranches.Where(pair => pair.Value == branchId)
                .Select(pair => pair.Key).ToFrozenSet(StringComparer.Ordinal);
            if (database == Guid.Empty || locations.Count == 0 || !grant.BranchIds.Contains(branchId, StringComparer.Ordinal) ||
                !Matches(session, grant, now))
                throw Denied();
            var safeSession = session with
            {
                Roles = session.Roles.ToFrozenSet(StringComparer.Ordinal),
                Permissions = session.Permissions.ToFrozenSet(StringComparer.Ordinal),
            };
            var scope = new BranchInventoryWriteScope(safeSession.UserId, new BranchReadScope(
                safeSession.TenantId, branchId, database, Guid.NewGuid(), locations));
            _snapshot = new(scope, safeSession, grant, signedGrant, activationLease, accessToken);
        }
    }

    public BranchInventoryWriteScope DemandCurrent(BranchInventoryWriteOperation operation)
    {
        lock (_gate)
        {
            DemandAdjustment(operation);
            return Read().State.Scope;
        }
    }

    public void Commit(BranchInventoryWriteOperation operation, BranchInventoryWriteScope expected,
        Action commit, CancellationToken ct)
    {
        lock (_gate)
        {
            ct.ThrowIfCancellationRequested();
            DemandAdjustment(operation);
            var actual = Read().State.Scope;
            if (actual.UserId != expected.UserId || actual.Branch.AccessStamp != expected.Branch.AccessStamp ||
                actual.Branch.DatabaseInstanceId != expected.Branch.DatabaseInstanceId ||
                actual.Branch.TenantId != expected.Branch.TenantId || actual.Branch.BranchId != expected.Branch.BranchId ||
                !actual.Branch.AllowedLocationIds.SetEquals(expected.Branch.AllowedLocationIds))
                throw Denied();
            commit();
        }
    }

    public T WithCurrent<T>(Func<BranchInventoryAdjustmentOnlineContext, T> callback)
    {
        lock (_gate)
        {
            var (state, now) = Read();
            if (now - state.Grant.IssuedAt > TimeSpan.FromMinutes(5)) throw Denied();
            return callback(new(state.Scope.Branch.DatabaseInstanceId, state.Scope.Branch.AccessStamp,
                state.Session, state.Grant, now));
        }
    }

    public string DemandTransientBearer(BranchInventoryAdjustmentOnlineContext context)
    {
        lock (_gate)
        {
            var (state, now) = Read();
            if (now - state.Grant.IssuedAt > TimeSpan.FromMinutes(5) ||
                context.VerifiedDatabaseInstanceId != state.Scope.Branch.DatabaseInstanceId ||
                context.AccessStamp != state.Scope.Branch.AccessStamp ||
                !ReferenceEquals(context.Session, state.Session) || !ReferenceEquals(context.FreshGrant, state.Grant))
                throw Denied();
            return state.AccessToken;
        }
    }

    public (string SignedGrant, string ActivationLease, string AccessToken, DateTimeOffset TrustedNow)
        ReadCurrent(InventoryAdjustmentStagingBinding exact)
    {
        lock (_gate)
        {
            var (s, now) = Read();
            if (s.Scope.Branch.AccessStamp != exact.AccessStamp || s.Scope.Branch.DatabaseInstanceId != exact.DatabaseInstanceId ||
                s.Scope.Branch.BranchId != exact.BranchId || !s.Scope.Branch.AllowedLocationIds.Contains(exact.StockLocationId) ||
                s.Session.TenantId != exact.TenantId || s.Session.UserId != exact.UserId ||
                s.Session.ActivationId != exact.ActivationId || s.Session.DeviceId != exact.DeviceId)
                throw Denied();
            return (s.SignedGrant, s.ActivationLease, s.AccessToken, now);
        }
    }

    private (Snapshot State, DateTimeOffset Now) Read()
    {
        var now = TrustedNow();
        if (_snapshot is not { } state) throw Denied();
        if (state.Scope.Branch.DatabaseInstanceId != currentVerifiedDatabase() || !Matches(state.Session, state.Grant, now))
        {
            _snapshot = null;
            throw Denied();
        }
        return (state, now);
    }

    private DateTimeOffset TrustedNow()
    {
        var now = clock.UtcNow.ToUniversalTime();
        if (now < _highWater)
        {
            _snapshot = null;
            throw Denied();
        }
        _highWater = now;
        return now;
    }

    private static bool Matches(UserSessionSnapshot session, VerifiedOfflineBranchGrant grant, DateTimeOffset now) =>
        session.IsValidAt(now) && now >= grant.IssuedAt && now < grant.ExpiresAt &&
        session.IssuedAt <= grant.IssuedAt && grant.ExpiresAt <= session.ExpiresAt &&
        session.TenantId == grant.TenantId && session.UserId == grant.UserId.ToString(CultureInfo.InvariantCulture) &&
        session.ActivationId == grant.ActivationId && session.DeviceId == grant.DeviceId &&
        session.HasPermission("inventory.adjust") && grant.Permissions.Contains("inventory.adjust", StringComparer.Ordinal);

    private static void DemandAdjustment(BranchInventoryWriteOperation operation)
    {
        if (operation != BranchInventoryWriteOperation.Adjustment) throw Denied();
    }

    private static UnauthorizedAccessException Denied() =>
        new("The selected branch adjustment authorization is no longer current.");

    private sealed record Snapshot(BranchInventoryWriteScope Scope, UserSessionSnapshot Session,
        VerifiedOfflineBranchGrant Grant, string SignedGrant, string ActivationLease, string AccessToken)
    {
        public override string ToString() => "[Connected branch authorization]";
    }
}
