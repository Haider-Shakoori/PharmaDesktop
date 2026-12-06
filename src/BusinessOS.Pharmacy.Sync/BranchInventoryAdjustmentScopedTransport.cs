using BusinessOS.Pharmacy.Application.Abstractions.Sync;

namespace BusinessOS.Pharmacy.Sync;

// Unregistered transport adapter. The host must supply the transient bearer of the exact
// verified session under the coordinator's authority fence, never a persisted or legacy token.
public sealed class BranchInventoryAdjustmentScopedTransport(IBranchCloudSyncTransport transport)
{
    public async Task<BranchInventoryAdjustmentTransportResult?> BeginSendAsync(
        string verifiedSessionAccessToken, BranchInventoryAdjustmentOnlineContext context,
        BranchInventoryAdjustmentDispatch request, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(verifiedSessionAccessToken);
        ct.ThrowIfCancellationRequested();
        if (context.VerifiedDatabaseInstanceId != request.DatabaseInstanceId ||
            context.FreshGrant.Revision != request.CurrentRevision ||
            context.Session.TenantId != request.TenantId || context.Session.UserId != request.UserId ||
            context.Session.ActivationId != request.ActivationId || context.Session.DeviceId != request.DeviceId)
            throw new UnauthorizedAccessException("The authenticated branch adjustment context changed.");

        // Wire DTO only; do not insert into or acknowledge rows from the legacy outbox.
        var wire = new CloudSyncOutboxItem(request.LocalId, request.TenantId, request.UserId,
            BranchInventoryAdjustmentDispatch.Operation, request.IdempotencyKey, request.PayloadJson, 0, context.TrustedNow);
        // Call the exact scoped send immediately, before the first await.
        var sending = transport.PushBranchAsync(verifiedSessionAccessToken, request.CurrentRevision, [wire], ct);
        var result = await sending.ConfigureAwait(false);
        if (result.Count != 1 || result[0].Status != "accepted" || result[0].RequiresReconciliation ||
            result[0].BranchAdjustmentReceipt is not { } receipt || receipt.IdempotencyKey != request.IdempotencyKey ||
            receipt.LocalId != request.LocalId || receipt.ServerId != result[0].ServerId)
            return null;
        return new(receipt.LocalId, receipt.IdempotencyKey, receipt.AcceptanceId, receipt.ServerId, receipt.AcceptanceReceipt);
    }
}
