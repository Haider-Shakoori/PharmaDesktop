using System.Globalization;
using System.Text.Json;
using BusinessOS.Pharmacy.Application.Abstractions.Sync;
using BusinessOS.Pharmacy.Licensing;

namespace BusinessOS.Pharmacy.Sync;

/// <summary>
/// Opt-in online transport for a proof-verified v2 connected session.
/// Never feeds a legacy login/store, grants offline rights, or retries against v1.
/// Server authority is rechecked on every call.
/// </summary>
public sealed class ConnectedWindowsSyncTransport : IBranchCloudSyncTransport, IDisposable
{
    private readonly ConnectedWindowsSession _session;
    private readonly CloudSyncClient _client;
    private readonly HttpClient? _ownedPreviewHttp;

    public ConnectedWindowsSyncTransport(ConnectedWindowsSession session, HttpMessageHandler? handler = null)
    {
        _session = RequireSession(session);
        DemandSession(session.AccessToken);
        _client = new CloudSyncClient(Options(), handler);
    }

    private ConnectedWindowsSyncTransport(ConnectedWindowsSession session, HttpClient pinnedPreviewHttp)
    {
        _session = RequireSession(session);
        DemandSession(session.AccessToken);
        _ownedPreviewHttp = pinnedPreviewHttp;
        _client = new CloudSyncClient(pinnedPreviewHttp, Options());
    }

    // Only the existing certificate-pinned HTTPS loopback factory may supply
    // this alternate origin. No production configuration can redirect tokens.
    public static ConnectedWindowsSyncTransport CreateLoopbackPreview(ConnectedWindowsSession session,
        int port, string certificateSha256, string signingPublicKey)
    {
        var (_, http) = StandaloneActivationClient.CreateLoopbackPreview(port, certificateSha256, signingPublicKey);
        try
        {
            http.BaseAddress = new Uri(FormattableString.Invariant($"https://127.0.0.1:{port}"));
            return new ConnectedWindowsSyncTransport(session, http);
        }
        catch
        {
            http.Dispose();
            throw;
        }
    }

    private static ConnectedWindowsSession RequireSession(ConnectedWindowsSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (string.IsNullOrWhiteSpace(session.ActivationId) || string.IsNullOrWhiteSpace(session.TenantId) ||
            string.IsNullOrWhiteSpace(session.AccessToken) || session.UserId <= 0)
            throw Denied();
        return session;
    }

    private static CloudSyncOptions Options() => new("https://darmaltoon.com",
        PushPath: "/api/v2/desktop/sync/push", PullPath: "/api/v2/desktop/sync/pull",
        StatusPath: "/api/v2/desktop/sync/status");

    public async Task<IReadOnlyList<ConnectedBranchChoice>> ListBranchesAsync(CancellationToken ct = default)
    {
        DemandSession(_session.AccessToken);
        var data = await _client.ReadConnectedScopeAsync(_session.AccessToken, ct);
        DemandSession(_session.AccessToken);
        try
        {
            var ids = data.GetProperty("branch_ids");
            if (ids.ValueKind != JsonValueKind.Array || ids.GetArrayLength() == 0)
                throw Denied();
            // ParseScope validates the entire identity, permissions, and
            // branch/location catalog, not only the chosen first branch.
            var first = ids[0].GetString() ?? throw Denied();
            _ = ParseScope(data, _session, first);
            return data.GetProperty("branches").EnumerateArray().Select(row =>
            {
                var id = row.GetProperty("id").GetString()!;
                var name = row.TryGetProperty("name", out var label) && label.ValueKind == JsonValueKind.String
                    ? label.GetString() : null;
                return new ConnectedBranchChoice(id, name is { Length: > 0 and <= 128 } && !name.Any(char.IsControl) ? name : id);
            }).ToArray();
        }
        catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException or ArgumentException or JsonException or FormatException)
        {
            throw Denied();
        }
    }

    public Task<CloudSyncPlatformPolicy> GetPolicyAsync(CancellationToken ct = default)
    {
        DemandSession(_session.AccessToken);
        return _client.GetPolicyAsync(_session.AccessToken, ct);
    }

    /// <summary>Explicit online selection; auto-select only if there is exactly one assigned branch.</summary>
    public async Task<BranchSyncScope> SelectScopeAsync(string? branchId = null, CancellationToken ct = default)
    {
        DemandSession(_session.AccessToken);
        var data = await _client.ReadConnectedScopeAsync(_session.AccessToken, ct);
        DemandSession(_session.AccessToken);
        return ParseScope(data, _session, branchId);
    }

    internal static BranchSyncScope ParseScope(JsonElement data, ConnectedWindowsSession session, string? branchId)
    {
        string Need(JsonElement value, string field)
        {
            if (value.ValueKind != JsonValueKind.Object)
                throw Denied();
            var fields = value.EnumerateObject().Where(x => x.NameEquals(field)).Take(2).ToArray();
            if (fields.Length != 1 || fields[0].Value.ValueKind != JsonValueKind.String ||
                fields[0].Value.GetString() is not { Length: > 0 and <= 128 } text || text.Any(char.IsControl))
                throw Denied();
            return text;
        }

        HashSet<string> Ids(string field)
        {
            var items = data.GetProperty(field);
            if (items.ValueKind != JsonValueKind.Array || items.GetArrayLength() > 10000)
                throw Denied();
            var result = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in items.EnumerateArray())
                if (item.ValueKind != JsonValueKind.String || item.GetString() is not { Length: > 0 and <= 128 } id ||
                    id.Any(char.IsControl) || !result.Add(id))
                    throw Denied();
            return result;
        }

        try
        {
            var user = session.UserId.ToString(CultureInfo.InvariantCulture);
            if (Need(data, "tenant_id") != session.TenantId || Need(data, "user_id") != user ||
                data.GetProperty("schema_version").GetInt32() != 1 ||
                data.GetProperty("offline_authorized").ValueKind != JsonValueKind.False ||
                Need(data, "enforcement") != "preview_only" || Need(data, "mode") is not ("all" or "assigned"))
                throw Denied();
            var revision = BranchSyncScope.RequireRevision(Need(data, "revision"));
            var branches = Ids("branch_ids");
            var locations = Ids("location_ids");
            var permissions = Ids("permissions");
            if (branchId is null)
                branchId = branches.Count == 1 ? branches.Single() : throw Denied();
            if (!branches.Contains(branchId))
                throw Denied();

            var branchRows = data.GetProperty("branches");
            if (branchRows.ValueKind != JsonValueKind.Array || branchRows.GetArrayLength() != branches.Count ||
                !branches.SetEquals(branchRows.EnumerateArray().Select(row => Need(row, "id"))) ||
                branchRows.EnumerateArray().Select(row => Need(row, "id")).Distinct(StringComparer.Ordinal).Count() != branches.Count)
                throw Denied();
            var locationRows = data.GetProperty("locations");
            if (locationRows.ValueKind != JsonValueKind.Array || locationRows.GetArrayLength() != locations.Count)
                throw Denied();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var selected = new List<string>();
            foreach (var row in locationRows.EnumerateArray())
            {
                var id = Need(row, "id");
                var parent = Need(row, "branch_id");
                if (!locations.Contains(id) || !branches.Contains(parent) || !seen.Add(id))
                    throw Denied();
                if (parent == branchId)
                    selected.Add(id);
            }
            return new BranchSyncScope(session.TenantId, user, session.ActivationId, branchId, revision,
                selected, permissions.Contains("pos.sell"), Guid.NewGuid());
        }
        catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException or ArgumentException or JsonException or FormatException)
        {
            throw Denied();
        }
    }

    public Task<CloudSyncPullPage> PullBranchAsync(string accessToken, string revision, string stream,
        string? cursor, int limit, CancellationToken cancellationToken = default)
    {
        DemandSession(accessToken);
        return _client.PullBranchAsync(accessToken, BranchSyncScope.RequireRevision(revision), stream, cursor, limit, cancellationToken);
    }

    public Task<IReadOnlyList<CloudSyncPushAcknowledgement>> PushBranchAsync(string accessToken, string revision,
        IReadOnlyList<CloudSyncOutboxItem> events, CancellationToken cancellationToken = default)
    {
        DemandSession(accessToken);
        if (events.Any(e => e.TenantId != _session.TenantId ||
            e.ActorUserId != _session.UserId.ToString(CultureInfo.InvariantCulture)))
            throw Denied();
        return _client.PushBranchAsync(accessToken, BranchSyncScope.RequireRevision(revision), events, cancellationToken);
    }

    private void DemandSession(string token)
    {
        if (!string.Equals(token, _session.AccessToken, StringComparison.Ordinal) ||
            _session.ExpiresAt <= DateTimeOffset.UtcNow)
            throw Denied();
    }

    private static CloudSyncAuthorizationException Denied() =>
        new("Connected session or current branch selection is unavailable. Retain pending transactions and sign in again.");

    public void Dispose()
    {
        _client.Dispose();
        _ownedPreviewHttp?.Dispose();
    }
}

public sealed record ConnectedBranchChoice(string Id, string Name);
