using System.Security.Cryptography;
using System.Text;
using BusinessOS.Pharmacy.Application.Abstractions.Branches;
using BusinessOS.Pharmacy.Application.Abstractions.Sync;
using BusinessOS.Pharmacy.Licensing;

namespace BusinessOS.Pharmacy.Sync;

/// <summary>Opt-in operational sale push only. The sidecar is never used to acknowledge
/// real sales; no legacy sync is started and there is no operational pull fallback.</summary>
public sealed class ConnectedBranchSalePush(ConnectedBranchSyncScope scopes, IBranchOperationAuthority workspace,
    IUserSessionStore sessions, ISignedDesktopSessionVerifier verifier, IBranchCloudSyncTransport transport,
    IBranchOriginalSaleOutbox outbox)
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<int> PushOnceAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var expected = scopes.Capture();
            if (!expected.CanPostSales) return 0;
            var initial = await ReadPinnedAsync(expected, ct);
            async Task<BranchSyncScope?> Current(CancellationToken token)
            {
                var current = await ReadPinnedAsync(expected, token);
                if (!string.Equals(initial.AccessToken, current.AccessToken, StringComparison.Ordinal))
                    throw Denied();
                return scopes.Capture();
            }

            var candidates = await outbox.ReadPendingAsync(expected, ct);
            var coordinator = new BranchCloudSync(transport, new PushOnlyStore(outbox), Current);
            return await coordinator.PushOriginalSalesAsync(expected, initial.AccessToken, candidates, ct);
        }
        finally { _gate.Release(); }
    }

    private async Task<DesktopSessionState> ReadPinnedAsync(BranchSyncScope expected, CancellationToken ct)
    {
        var state = await sessions.LoadAsync(ct) ?? throw Denied();
        if (string.IsNullOrWhiteSpace(state.AccessToken) || state.AccessToken.Length > 8192) throw Denied();
        var signed = verifier.Verify(state.AccessToken);
        var binding = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(state.AccessToken)));
        return workspace.WithCurrent(s =>
        {
            ct.ThrowIfCancellationRequested();
            if (!expected.Matches(scopes.Capture()) || s.SessionBinding != binding ||
                signed.TenantId != s.Branch.TenantId || signed.UserId != s.UserId ||
                signed.ActivationId != s.ActivationId || signed.DeviceId != s.DeviceId ||
                signed.TenantId != state.User.TenantId || signed.UserId != state.User.UserId ||
                signed.ActivationId != state.User.ActivationId || signed.DeviceId != state.User.DeviceId ||
                !signed.Permissions.Contains("pos.sell"))
                throw Denied();
            return state;
        });
    }

    private static CloudSyncAuthorizationException Denied() =>
        new("The protected branch or signed sync session changed. Original transactions remain pending.");

    private sealed class PushOnlyStore(IBranchOriginalSaleOutbox outbox) : IBranchCloudSyncStore
    {
        public bool CanAcceptOperationalPushes => true;
        public Task<string?> ReadCheckpointAsync(BranchSyncScope scope, string stream, CancellationToken ct) =>
            throw new InvalidOperationException("Operational pull materialization is not enabled.");
        public Task ApplyPageAsync(BranchSyncScope scope, string stream, string? expectedCursor,
            string? nextCursor, IReadOnlyList<CloudSyncRemoteRecord> records, CancellationToken ct) =>
            throw new InvalidOperationException("Operational pull materialization is not enabled.");
        public Task AcceptOriginalAsync(BranchSyncScope scope, CloudSyncOutboxItem original,
            string? serverId, DateTimeOffset? serverUpdatedAt, CancellationToken ct) =>
            outbox.AcceptOriginalAsync(scope, original, serverId, serverUpdatedAt, ct);
    }
}
