using BusinessOS.Pharmacy.Application.Abstractions.Sync;
using BusinessOS.Pharmacy.Licensing;

namespace BusinessOS.Pharmacy.Sync;

/// <summary>Online-only adjustment journal. Never auto-replays, mutates stock locally, or grants offline authority.</summary>
public sealed class ProtectedConnectedAdjustmentJournal(ConnectedWindowsWorkspace workspace, ConnectedWindowsAdjustmentStore store)
{
    private readonly SemaphoreSlim _operations = new(1, 1);

    public async Task<ConnectedAdjustmentIntent?> InspectAsync(CancellationToken ct = default)
    {
        await _operations.WaitAsync(ct);
        try { return store.Read(await workspace.VerifyCurrentAsync(ct)); }
        finally { _operations.Release(); }
    }

    public async Task<ConnectedAdjustmentIntent> SubmitAsync(CloudSyncOutboxItem original, CancellationToken ct = default)
    {
        await _operations.WaitAsync(ct);
        try
        {
            var scope = await workspace.VerifyCurrentAsync(ct);
            var retained = store.Retain(scope, original);
            return await SendAsync(scope, retained, ct);
        }
        finally { _operations.Release(); }
    }

    public async Task<ConnectedAdjustmentIntent?> RetryAsync(CancellationToken ct = default)
    {
        await _operations.WaitAsync(ct);
        try
        {
            var scope = await workspace.VerifyCurrentAsync(ct);
            var retained = store.Read(scope);
            return retained is null ? null : await SendAsync(scope, retained, ct);
        }
        finally { _operations.Release(); }
    }

    private async Task<ConnectedAdjustmentIntent> SendAsync(BranchSyncScope scope, ConnectedAdjustmentIntent retained, CancellationToken ct)
    {
        if (retained.ScopeRevision != scope.Revision)
            throw new CloudSyncAuthorizationException("Branch authority changed. Review the original retained adjustment before retrying.");
        if (retained.ServerId is not null) return retained;
        var reply = await workspace.SubmitProtectedAdjustmentAsync(retained.Original, scope, ct);
        if (reply.Status != "accepted" || reply.Retryable || reply.RequiresReconciliation)
            return retained;
        if (reply.BranchAdjustmentReceipt is null) throw new CloudSyncAuthorizationException("Missing verified adjustment receipt.");
        var current = await workspace.VerifyCurrentAsync(ct);
        if (!current.Matches(scope))
            throw new CloudSyncAuthorizationException("Current authority changed. The original adjustment remains retained.");
        store.Accept(scope, retained.Original, new ConnectedAdjustmentAcceptance(reply.IdempotencyKey, reply.Status, reply.Retryable, reply.ServerId, reply.RequiresReconciliation));
        return retained with { ServerId = reply.ServerId };
    }
}
