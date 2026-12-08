using BusinessOS.Pharmacy.Application.Abstractions.Sync;

namespace BusinessOS.Pharmacy.Sync;

/// <summary>
/// Call only after obtaining current branch authority. The original request is
/// persisted before network I/O. Rejections and uncertain results remain retained.
/// </summary>
public sealed class NativePurchaseCommandJournal(INativePurchaseRequestStore store, CloudSyncClient client)
{
    public async Task<CloudSyncPushAcknowledgement> SubmitAsync(NativePurchaseCommand command,
        string accessToken, string currentScopeRevision, CancellationToken cancellationToken = default)
    {
        if (command.ScopeRevision != currentScopeRevision)
            throw new InvalidOperationException("Refresh branch authority and review the original purchase.");
        await store.RetainAsync(command.Event, cancellationToken);
        return await SendAsync(command, accessToken, cancellationToken);
    }

    public async Task<CloudSyncPushAcknowledgement?> RetryAsync(string accessToken, string currentScopeRevision,
        CancellationToken cancellationToken = default)
    {
        var pending = await store.PendingAsync(cancellationToken);
        if (pending is null) return null;
        var command = NativePurchaseCommand.Restore(pending);
        if (command.ScopeRevision != currentScopeRevision)
            throw new InvalidOperationException("Branch scope changed; original purchase request retained.");
        return await SendAsync(command, accessToken, cancellationToken);
    }

    private async Task<CloudSyncPushAcknowledgement> SendAsync(NativePurchaseCommand command,
        string accessToken, CancellationToken cancellationToken)
    {
        var acknowledgement = await client.PushPurchaseCommandAsync(accessToken, command, cancellationToken);
        if (acknowledgement.Status == "accepted")
            await store.RecordAcceptedAsync(command.Event.IdempotencyKey, acknowledgement.ServerId!, cancellationToken);
        return acknowledgement;
    }
}
