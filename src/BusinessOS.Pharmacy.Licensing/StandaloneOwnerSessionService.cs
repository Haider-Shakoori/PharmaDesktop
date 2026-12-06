using System.Diagnostics;
using System.Runtime.Versioning;
using BusinessOS.Pharmacy.Application.Abstractions.Authentication;
using BusinessOS.Pharmacy.Application.Abstractions.Persistence;
using BusinessOS.Pharmacy.Application.Abstractions.Time;
using BusinessOS.Pharmacy.Domain.Authentication;

namespace BusinessOS.Pharmacy.Licensing;

/// <summary>
/// The first locally enrolled owner is authenticated against the confirmed
/// database. No cloud credentials, legacy lease or remote login are involved.
/// Staff administration is a separate local quota-enforced integration.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class StandaloneOwnerSessionService(
    StandaloneRuntimeLicense runtime, IStandaloneAdminBootstrapStore administrators, StandaloneAccessAuthority access, IClock clock) : IUserSessionService
{
    private static readonly IReadOnlySet<string> ArchivePermissions = new HashSet<string>(StringComparer.Ordinal)
    {
        "dashboard.view", "reports.view", "archive.backup", "archive.renewal",
    };
    private readonly object _gate = new();
    private readonly SemaphoreSlim _loginGate = new(1, 1);
    private UserSessionSnapshot? _session;
    private long _signedIn;
    private long _lastFailure;
    private int _failures;

    public UserSessionSnapshot? Current
    {
        get
        {
            lock (_gate)
            {
                var identity = runtime.Identity;
                if (_session is null || identity is null || identity.TenantId != _session.TenantId ||
                    identity.ActivationId != _session.ActivationId || identity.DeviceId != _session.DeviceId ||
                    Stopwatch.GetElapsedTime(_signedIn) >= TimeSpan.FromHours(8))
                    return null;
                if (runtime.CanWrite) return _session;
                var permissions = _session.Roles.Contains("owner") ? ArchivePermissions : _session.Permissions
                    .Where(x => x is "dashboard.view" or "reports.view").ToHashSet(StringComparer.Ordinal);
                return _session with { Permissions = permissions };
            }
        }
    }

    public async Task<UserSessionSnapshot> LoginAsync(string email, string password, bool allowOfflineSignIn,
        CancellationToken cancellationToken = default)
    {
        await _loginGate.WaitAsync(cancellationToken);
        try
        {
            lock (_gate) _session = null;
            if (_failures >= 5 && Stopwatch.GetElapsedTime(_lastFailure) < TimeSpan.FromSeconds(30))
                throw new InvalidOperationException("Try again in 30 seconds.");
            var identity = runtime.Identity ?? throw new InvalidOperationException("A confirmed local pharmacy is required.");
            var username = await new WindowsStandaloneV2AdminCredentials(administrators)
                .VerifyAsync(identity, email, password, cancellationToken);
            var staff = username is null ? await access.AuthenticateAsync(identity, email, password, cancellationToken) : null;
            if (username is null && staff is null)
            {
                _lastFailure = Stopwatch.GetTimestamp();
                _failures++;
                throw new InvalidOperationException("Invalid local username or password.");
            }
            if (runtime.Identity is not { } current || current.DatabaseId != identity.DatabaseId ||
                current.ActivationId != identity.ActivationId)
                throw new InvalidOperationException("The confirmed database changed during sign-in.");
            _failures = 0;
            var now = clock.UtcNow;
            lock (_gate)
            {
                _signedIn = Stopwatch.GetTimestamp();
                _session = staff is null
                    ? new UserSessionSnapshot("standalone-owner", identity.TenantId, identity.ActivationId,
                        identity.DeviceId, username!, username!, new HashSet<string>(StringComparer.Ordinal) { "owner" },
                        StandaloneAccessAuthority.OwnerPermissions, now, now.AddHours(8))
                    : new UserSessionSnapshot(staff.UserId, identity.TenantId, identity.ActivationId,
                        identity.DeviceId, staff.Name, staff.Login, staff.Roles, staff.Permissions, now, now.AddHours(8));
            }
            return Current ?? throw new InvalidOperationException("Local sign-in did not establish a session.");
        }
        finally { _loginGate.Release(); }
    }

    public Task<UserSessionSnapshot> RefreshAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Current ?? throw new InvalidOperationException("Sign in locally again."));
    }

    public Task LogoutAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate) _session = null;
        return Task.CompletedTask;
    }
}
