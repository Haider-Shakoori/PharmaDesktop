using System.Net;
using BusinessOS.Pharmacy.Application.Abstractions.Time;
using BusinessOS.Pharmacy.Domain.Licensing;
using BusinessOS.Pharmacy.Licensing;

namespace BusinessOS.Pharmacy.LocalServer.Runtime;

internal enum LanAccessDecision
{
    Allowed,
    Expired,
    Denied,
    VerificationRequired,
}

/// <summary>Process-local, monotonic authorization for the independent LAN listener.</summary>
internal sealed class LanAccessGate(LanStartupLicense licenses, IClock clock, TimeProvider ticks, LanLicenseCheck initial)
{
    private readonly object _lock = new();
    private readonly SemaphoreSlim _refresh = new(1, 1);
    private EntitlementSnapshot _current = initial.Entitlement;
    private DateTimeOffset _trustedAnchor = initial.TrustedNow;
    private long _anchorTimestamp = ticks.GetTimestamp();
    private bool _denied;
    private bool _verificationRequired;

    public LanAccessDecision CurrentDecision
    {
        get
        {
            lock (_lock)
            {
                if (_denied) return LanAccessDecision.Denied;
                var now = ObserveTime();
                if (!Usable(_current, now)) return LanAccessDecision.Expired;
                return _verificationRequired ? LanAccessDecision.VerificationRequired : LanAccessDecision.Allowed;
            }
        }
    }

#if DARMALTOON_LAN_REHEARSAL
    // The caller owns the explicit database transaction and rolls back on any
    // non-Allowed result. Synchronize final admission with the local denial
    // latch. Commit itself is synchronous and must not call back into licensing.
    internal LanAccessDecision CompleteRehearsalWrite(Action commit, CancellationToken token)
    {
        lock (_lock)
        {
            token.ThrowIfCancellationRequested();
            if (_denied) return LanAccessDecision.Denied;
            if (_verificationRequired) return LanAccessDecision.VerificationRequired;
            if (!Usable(_current, ObserveTime())) return LanAccessDecision.Expired;
            // Linearization point: if admitted now, the complete commit can
            // finish even if the clock advances during the database call.
            commit();
            return LanAccessDecision.Allowed;
        }
    }
#endif

    internal (EntitlementSnapshot Entitlement, DateTimeOffset TrustedNow)? GetExpiredReadScope()
    {
        lock (_lock)
        {
            var now = ObserveTime();
            if (_denied || _verificationRequired || Usable(_current, now))
                return null;

            var expired = now >= _current.ExpiresAt ||
                _current.SubscriptionExpiresAt is { } end && now >= end ||
                _current.SubscriptionState == SubscriptionState.Trial &&
                _current.TrialExpiresAt is { } trialEnd && now >= trialEnd;
            return expired ? (_current, now) : null;
        }
    }

    public async Task RevalidateAsync(CancellationToken cancellationToken)
    {
        await _refresh.WaitAsync(cancellationToken);
        try
        {
            lock (_lock)
            {
                if (_denied) return;
            }

            LanLicenseCheck? verified;
            try
            {
                verified = await licenses.CheckAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (LicenseApiException error) when (error.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden ||
                                                    StartupLicenseRefresh.IsAuthoritativeRejection(error))
            {
                // A verified authority denial must not reopen on a later outage.
                lock (_lock) _denied = true;
                return;
            }
            catch (Exception)
            {
                // Invalid evidence or ambiguous HTTP failure cannot authorize traffic.
                lock (_lock) _verificationRequired = true;
                return;
            }

            lock (_lock)
            {
                var now = ObserveTime(verified?.TrustedNow);
                if (verified is null)
                {
                    _verificationRequired = true;
                    return;
                }

                var next = verified.Entitlement;
                if (!SameScope(_current, next))
                {
                    _verificationRequired = true;
                    return;
                }

                // The desktop's old cache cannot replace a fresher live lease
                // or clear a failure. A new valid online decision is required.
                if (!verified.VerifiedOnline) return;
                if (next.LicenseVersion < _current.LicenseVersion || next.IssuedAt < _current.IssuedAt ||
                    !Usable(next, now))
                {
                    _verificationRequired = true;
                    return;
                }

                _current = next;
                _verificationRequired = false;
            }
        }
        finally
        {
            _refresh.Release();
        }
    }

    private DateTimeOffset ObserveTime(DateTimeOffset? verifiedTime = null)
    {
        var stamp = ticks.GetTimestamp();
        var elapsed = ticks.GetElapsedTime(_anchorTimestamp, stamp);
        var predicted = _trustedAnchor + (elapsed > TimeSpan.Zero ? elapsed : TimeSpan.Zero);
        var utcNow = clock.UtcNow;
        var now = predicted > utcNow ? predicted : utcNow;
        if (verifiedTime is { } remote && remote > now) now = remote;

        _trustedAnchor = now;
        _anchorTimestamp = stamp;
        return now;
    }

    private static bool SameScope(EntitlementSnapshot left, EntitlementSnapshot right) =>
        left.TenantId == right.TenantId && left.SubscriptionId == right.SubscriptionId && left.LicenseId == right.LicenseId &&
        left.ActivationId == right.ActivationId && string.Equals(left.DeviceId, right.DeviceId, StringComparison.OrdinalIgnoreCase);

    private static bool Usable(EntitlementSnapshot entitlement, DateTimeOffset now) =>
        entitlement.IsOfflineLeaseValidAt(now) &&
        entitlement.SubscriptionState is (SubscriptionState.Active or SubscriptionState.Trial or SubscriptionState.GracePeriod) &&
        (entitlement.SubscriptionExpiresAt is not { } end || now < end) &&
        (entitlement.SubscriptionState != SubscriptionState.Trial || entitlement.TrialExpiresAt is not { } trialEnd || now < trialEnd);
}
