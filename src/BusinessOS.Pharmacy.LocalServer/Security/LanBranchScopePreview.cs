using BusinessOS.Pharmacy.Application.Abstractions.Networking;
using BusinessOS.Pharmacy.Application.Abstractions.Time;
using BusinessOS.Pharmacy.Licensing;

namespace BusinessOS.Pharmacy.LocalServer.Security;

/// <summary>Online, terminal-bound metadata for an isolated LAN rehearsal; never releases the cloud bearer.</summary>
public sealed class LanBranchScopePreview(ISignedDesktopSessionVerifier verifier, IClock clock) : IDisposable
{
    private readonly HttpClient _http = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
    {
        Timeout = TimeSpan.FromSeconds(12),
    };
    private readonly object _gate = new();
    private readonly Dictionary<string, Session> _entries = new(StringComparer.Ordinal);

    public static bool Allows(string method, string? path) => (method, path) is
        ("GET", "/api/local/v1/health" or "/api/local/v1/server-info" or "/api/local/v1/access/branch-scope" or "/api/local/v1/branches/stock") or
        ("POST", "/api/local/v1/pairing/complete" or "/api/local/v1/auth/login" or "/api/local/v1/terminals/heartbeat");

    public async Task VerifyAsync(DesktopSessionState state, CancellationToken ct)
    {
        var catalog = await FetchAsync(state, ct);
        if (catalog.Branches.Count == 0)
            throw new UnauthorizedAccessException("No current branch assignment is available.");
    }

    public void Attach(LocalLanSessionPrincipal local, DesktopSessionState cloud)
    {
        var now = clock.UtcNow;
        if (!cloud.User.IsValidAt(now) || string.IsNullOrWhiteSpace(cloud.AccessToken) ||
            local.TenantId != cloud.User.TenantId || local.UserId != cloud.User.UserId ||
            local.ExpiresAt > cloud.User.ExpiresAt || local.ExpiresAt <= now)
            throw new UnauthorizedAccessException("The terminal session does not match the authenticated branch user.");
        lock (_gate)
        {
            foreach (var terminal in _entries.Where(pair => pair.Value.Local.ExpiresAt <= now).Select(pair => pair.Key).ToArray())
                _entries.Remove(terminal);
            if (_entries.Count >= 256 && !_entries.ContainsKey(local.TerminalId))
                throw new UnauthorizedAccessException("No branch preview sessions are available.");
            _entries[local.TerminalId] = new Session(local, cloud);
        }
    }

    public async Task<DesktopBranchCatalog> ReadCurrentAsync(LocalLanSessionPrincipal local, CancellationToken ct)
    {
        Session scope;
        lock (_gate) scope = Demand(local);
        var catalog = await FetchAsync(scope.Cloud, ct);
        lock (_gate)
        {
            if (!ReferenceEquals(scope, Demand(local)) || catalog.TenantId != local.TenantId || catalog.UserId != local.UserId)
                throw new UnauthorizedAccessException("The terminal branch session changed during verification.");
        }
        return catalog;
    }

    internal async Task<LanBranchStockAuthority> ReadInventoryAccessAsync(LocalLanSessionPrincipal local, CancellationToken ct)
    {
        Session scope;
        lock (_gate) scope = Demand(local);
        var access = await new DesktopBranchCatalogClient(_http, new SessionReader(scope.Cloud), verifier)
            .ReadInventoryAccessAsync(ct);
        lock (_gate)
        {
            if (!ReferenceEquals(scope, Demand(local)) || access.Catalog.TenantId != local.TenantId ||
                access.Catalog.UserId != local.UserId || access.ActivationId != scope.Cloud.User.ActivationId ||
                access.DeviceId != scope.Cloud.User.DeviceId)
                throw new UnauthorizedAccessException("The terminal branch session changed during verification.");
        }

        return new LanBranchStockAuthority(access, scope);
    }

    internal bool IsCurrent(LocalLanSessionPrincipal principal, object stamp)
    {
        lock (_gate) return ReferenceEquals(stamp, Demand(principal));
    }

    private Task<DesktopBranchCatalog> FetchAsync(DesktopSessionState state, CancellationToken ct) =>
        new DesktopBranchCatalogClient(_http, new SessionReader(state), verifier).ReadAsync(ct);

    private Session Demand(LocalLanSessionPrincipal principal)
    {
        if (!_entries.TryGetValue(principal.TerminalId, out var entry) ||
            entry.Local.SessionId != principal.SessionId || entry.Local.UserId != principal.UserId ||
            entry.Local.TenantId != principal.TenantId || principal.ExpiresAt != entry.Local.ExpiresAt ||
            clock.UtcNow >= entry.Local.ExpiresAt || !entry.Cloud.User.IsValidAt(clock.UtcNow))
            throw new UnauthorizedAccessException("A current online terminal branch session is required.");

        return entry;
    }

    public void Dispose()
    {
        lock (_gate) _entries.Clear();
        _http.Dispose();
    }

    private sealed class Session(LocalLanSessionPrincipal local, DesktopSessionState cloud)
    {
        public LocalLanSessionPrincipal Local { get; } = local;
        public DesktopSessionState Cloud { get; } = cloud;
    }

    private sealed class SessionReader(DesktopSessionState state) : IUserSessionStore
    {
        public Task<DesktopSessionState?> LoadAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<DesktopSessionState?>(state);
        public Task SaveAsync(DesktopSessionState value, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task ClearAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
