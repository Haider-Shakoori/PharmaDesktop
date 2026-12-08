using System.Security.Cryptography;
using System.Text;
using BusinessOS.Pharmacy.Application.Abstractions.Branches;
using BusinessOS.Pharmacy.Application.Abstractions.Sync;
using BusinessOS.Pharmacy.Licensing;

namespace BusinessOS.Pharmacy.Sync;

/// <summary>Explicit one-page stock-location pull with the same signed generation as the local writer.
/// No tenant-wide sync, operational balance imports or unrestricted stream selection.</summary>
public sealed class ConnectedBranchStockMetadataPull(ConnectedBranchSyncScope scopes, IBranchOperationAuthority workspace,
    IUserSessionStore sessions, ISignedDesktopSessionVerifier verifier, IBranchCloudSyncTransport transport,
    IBranchCloudSyncStore metadata)
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<int> PullOnceAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (metadata.CanAcceptOperationalPushes) throw Denied();
            var expected = scopes.Capture();
            var initial = await ReadPinnedAsync(expected, ct);
            async Task<BranchSyncScope?> Current(CancellationToken token)
            {
                var current = await ReadPinnedAsync(expected, token);
                if (!string.Equals(initial.AccessToken, current.AccessToken, StringComparison.Ordinal)) throw Denied();
                return scopes.Capture();
            }
            var sync = new BranchCloudSync(transport, metadata, Current);
            var page = await sync.PullPageAsync(expected, initial.AccessToken, "stock_locations", 100, ct);
            return page.Records.Count;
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
                !signed.Permissions.Contains("inventory.status") || !s.Permissions.Contains("inventory.status"))
                throw Denied();
            return state;
        });
    }

    private static CloudSyncAuthorizationException Denied() =>
        new("The signed stock-location synchronization session changed.");
}
