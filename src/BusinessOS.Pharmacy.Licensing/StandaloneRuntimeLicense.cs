using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using BusinessOS.Pharmacy.Application.Abstractions.Licensing;
using BusinessOS.Pharmacy.Application.Abstractions.Persistence;
using BusinessOS.Pharmacy.Application.Abstractions.Time;
using BusinessOS.Pharmacy.Domain.Licensing;

namespace BusinessOS.Pharmacy.Licensing;

/// <summary>Only the actual verified, confirmed local database may acquire the
/// standalone operational fence. A cached identity is not permission to write.</summary>
[SupportedOSPlatform("windows")]
public sealed class StandaloneRuntimeLicense(
    StandaloneActivationCoordinator coordinator, IStandaloneAdminBootstrapStore administrators, IClock clock)
    : ILicenseService, IStandaloneWriteGuard
{
    private readonly object _gate = new();
    private readonly SemaphoreSlim _verification = new(1, 1);
    private StandaloneEntitlement? _identity;
    private bool _allowed;
    private DateTimeOffset _observed;
    private long _observedStamp;
    private long _lastOnlineStamp;
    private bool _onlineObserved;
    private bool _onlineAttempted;
    private static readonly TimeSpan LocalInterval = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan OnlineInterval = TimeSpan.FromHours(6);
    private static readonly TimeSpan RetryInterval = TimeSpan.FromMinutes(5);

    public StandaloneEntitlement? Identity { get { lock (_gate) return _identity; } }
    public bool CanWrite { get { lock (_gate) return IsCurrentLocked(); } }
    public int BranchLimit { get { lock (_gate) { DemandWrite(); return _identity!.MaxBranches; } } }
    public int LanTerminalLimit { get { lock (_gate) { DemandWrite(); return _identity!.MaxLanTerminals; } } }

    public async Task<EntitlementSnapshot?> StartAsync(CancellationToken ct = default)
    {
        await _verification.WaitAsync(ct);
        try { return await CheckAsync(online: true, ct); }
        catch { lock (_gate) { _identity = null; _allowed = false; } throw; }
        finally { _verification.Release(); }
    }

    public async Task PollAsync(CancellationToken ct = default)
    {
        await _verification.WaitAsync(ct);
        try
        {
            var due = !_onlineAttempted || Stopwatch.GetElapsedTime(_lastOnlineStamp) >= (_onlineObserved ? OnlineInterval : RetryInterval);
            await CheckAsync(due, ct);
        }
        catch { lock (_gate) { _identity = null; _allowed = false; } throw; }
        finally { _verification.Release(); }
    }

    private async Task<EntitlementSnapshot?> CheckAsync(bool online, CancellationToken ct)
    {
        // Block new writes during revalidation. The previous confirmed identity
        // can only remain available for credential-checked archive access.
        lock (_gate) _allowed = false;
        StandaloneEntitlement? valid = null;
        if (online)
        {
            _onlineAttempted = true;
            _lastOnlineStamp = Stopwatch.GetTimestamp();
            try
            {
                await coordinator.VerifyOnlineAsync(ct);
                _lastOnlineStamp = Stopwatch.GetTimestamp();
                _onlineObserved = true;
                valid = await coordinator.ReadValidOfflineAsync(ct);
            }
            catch (Exception error) when (StandaloneVerificationFailure.IsTemporary(error, ct))
            {
                // Genuine transport/service failure: keep only the signed
                // remaining offline lease; never extend expiry or trust time.
                _onlineObserved = false;
                valid = await coordinator.ReadValidOfflineAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch
            {
                _onlineObserved = false;
                // The coordinator persists authoritative denial. Do not attempt
                // offline fallback for a rejection or signature error.
            }
        }
        else
        {
            valid = await coordinator.ReadValidOfflineAsync(ct);
            if (valid is null) _onlineObserved = false;
        }

        StandaloneEntitlement? identity;
        try
        {
            identity = valid ?? await coordinator.ReadConfirmedIdentityAsync(ct);
            if (identity is not null)
            {
            var db = await new WindowsStandaloneV2AdminCredentials(administrators).ReadIdentityAsync(identity, ct);
            if (identity.DatabaseId is null || db != identity.DatabaseId)
                throw new CryptographicException("The licensed database identity does not match the local administrator.");
            }
        }
        catch
        {
            lock (_gate) { _identity = null; _allowed = false; }
            throw;
        }
        var now = clock.UtcNow;
        lock (_gate)
        {
            _identity = identity;
            _observed = now;
            _observedStamp = Stopwatch.GetTimestamp();
            _allowed = valid is not null && identity is not null && now.ToUnixTimeSeconds() >= valid.IssuedAt &&
                now.ToUnixTimeSeconds() < valid.ExpiresAt;
            return IsCurrentLocked() ? Snapshot(_identity!) : null;
        }
    }

    private bool IsCurrentLocked()
    {
        if (!_allowed || _identity is null) return false;
        var elapsed = Stopwatch.GetElapsedTime(_observedStamp);
        var now = clock.UtcNow;
        var trusted = now > _observed + elapsed ? now : _observed + elapsed;
        return elapsed < LocalInterval && now.ToUnixTimeSeconds() >= _observed.ToUnixTimeSeconds() &&
            trusted.ToUnixTimeSeconds() < _identity.ExpiresAt;
    }

    public void DemandWrite()
    {
        lock (_gate)
            if (!IsCurrentLocked()) throw new InvalidOperationException("The standalone license does not authorize operational writes. Verify or renew the subscription.");
    }

    public void DemandRestore(string tenantId, Guid databaseId)
    {
        lock (_gate)
            if (!IsCurrentLocked() || _identity!.TenantId != tenantId || _identity.DatabaseId != databaseId)
                throw new InvalidOperationException("Restore requires the current licensed database identity and an active entitlement.");
    }

    public void Commit(Action commit, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(commit);
        lock (_gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsCurrentLocked()) throw new InvalidOperationException("The standalone license expired or was denied before commit.");
            commit();
        }
    }

    public Task<EntitlementSnapshot?> GetCachedEntitlementAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate) return Task.FromResult(IsCurrentLocked() ? Snapshot(_identity!) : null);
    }

    public Task<EntitlementSnapshot> ActivateAsync(string licenseKey, CancellationToken cancellationToken = default) =>
        throw new InvalidOperationException("Use the standalone activation wizard.");

    public async Task<EntitlementSnapshot> RefreshAsync(CancellationToken cancellationToken = default) =>
        await StartAsync(cancellationToken) ?? throw new InvalidOperationException("License verification did not authorize operation.");

    public static EntitlementSnapshot Snapshot(StandaloneEntitlement e) => new(
        e.TenantId, e.SubscriptionId, e.LicenseId, e.LicenseVersion, e.ActivationId, e.DeviceId,
        "desktop_only", e.Status == "trial" ? SubscriptionState.Trial : SubscriptionState.Active,
        DateTimeOffset.FromUnixTimeSeconds(e.IssuedAt), DateTimeOffset.FromUnixTimeSeconds(e.ExpiresAt),
        e.Features, TrialExpiresAt: e.Status == "trial" ? DateTimeOffset.FromUnixTimeSeconds(e.SubscriptionExpiresAt) : null,
        SubscriptionExpiresAt: DateTimeOffset.FromUnixTimeSeconds(e.SubscriptionExpiresAt));
}
