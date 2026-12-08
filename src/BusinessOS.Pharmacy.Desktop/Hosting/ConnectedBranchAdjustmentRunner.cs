using System.Text.Json;
using System.Security.Cryptography;
using System.Net.Http;
using BusinessOS.Pharmacy.Application.Abstractions.Branches;
using BusinessOS.Pharmacy.Application.Abstractions.Sync;
using BusinessOS.Pharmacy.Licensing;
using BusinessOS.Pharmacy.Persistence;
using BusinessOS.Pharmacy.Persistence.Branches;
using BusinessOS.Pharmacy.Sync;
using Microsoft.EntityFrameworkCore;

namespace BusinessOS.Pharmacy.Desktop.Hosting;

// Explicit connected-mode composition only. No startup registration or legacy outbox fallback.
internal sealed class ConnectedBranchAdjustmentRunner(
    IDbContextFactory<PharmacyDbContext> factory,
    IBranchInventoryWriteAuthority inventoryAuthority,
    IBranchInventoryAdjustmentAuthority current,
    BranchAdjustmentStagingProtection staging,
    BranchProductBatchLinkageLedger links,
    IBranchBatchIdentitySource serverIdentity,
    BranchInventoryAdjustmentScopedTransport transport,
    DesktopBranchAdjustmentAcceptanceVerifier receipts,
    Func<BranchInventoryAdjustmentOnlineContext, string> transientSessionBearer)
{
    public async Task<BranchInventoryAdjustmentResult> ProcessAsync(BranchInventoryPendingAdjustment pending,
        BranchStockMetadataGrant linkGrant, CancellationToken ct = default)
    {
        var queue = new BranchInventoryPendingAdjustments(factory, inventoryAuthority, new DenyReceipt());
        try
        {
            if (pending.Payload is not { Length: > 0 and <= 8192 } ||
                linkGrant.DatabaseInstanceId != pending.DatabaseInstanceId || linkGrant.AuthorityGeneration != pending.AccessStamp ||
                linkGrant.Scope.TenantId != pending.TenantId || linkGrant.Scope.UserId != pending.UserId ||
                linkGrant.Scope.BranchId != pending.BranchId || !linkGrant.Scope.IncludesLocation(pending.StockLocationId))
                return BranchInventoryAdjustmentResult.UnsupportedPending;
            var localBatch = ReadBatchId(pending.Payload);
            if (localBatch is null) return BranchInventoryAdjustmentResult.UnsupportedPending;
            var captured = current.WithCurrent(context => context);
            if (captured.VerifiedDatabaseInstanceId != pending.DatabaseInstanceId || captured.AccessStamp != pending.AccessStamp ||
                captured.Session.TenantId != pending.TenantId || captured.Session.UserId != pending.UserId ||
                captured.Session.ActivationId != linkGrant.Scope.ActivationId ||
                captured.FreshGrant.Revision != linkGrant.Scope.Revision)
                return BranchInventoryAdjustmentResult.Deferred;
            var envelope = await queue.ReadProtectedStagingEvidenceAsync(pending, ct).ConfigureAwait(false);
            if (envelope is null) return BranchInventoryAdjustmentResult.UnsupportedPending;
            var historical = staging.Unprotect(envelope, new(pending.TenantId, pending.UserId,
                captured.Session.ActivationId, captured.Session.DeviceId, pending.DatabaseInstanceId, pending.BranchId,
                pending.StockLocationId, localBatch, pending.IdempotencyKey, pending.PayloadSha256, pending.AccessStamp));
            var link = await links.ResolveAsync(linkGrant, new(pending.TenantId, pending.DatabaseInstanceId,
                pending.BranchId, pending.StockLocationId, localBatch), ct).ConfigureAwait(false);
            if (link is null) return BranchInventoryAdjustmentResult.UnsupportedPending;
            // Start an authenticated identity read only under the current fence; never send an
            // adjustment until the independent local match and this live exact identity both agree.
            var confirming = current.WithCurrent<Task<BranchServerBatchIdentity>?>(context =>
            {
                if (context.AccessStamp != pending.AccessStamp || context.FreshGrant.Revision != linkGrant.Scope.Revision)
                    return null;
                return serverIdentity.ReadBranchBatchIdentityAsync(transientSessionBearer(context), linkGrant.Scope,
                    pending.StockLocationId, link.ServerProductBatchId, ct);
            });
            if (confirming is null) return BranchInventoryAdjustmentResult.Deferred;
            var identity = await confirming.ConfigureAwait(false);
            if (identity.Revision != linkGrant.Scope.Revision || identity.BranchId != pending.BranchId ||
                identity.StockLocationId != pending.StockLocationId || identity.ServerBatchId != link.ServerProductBatchId)
                return BranchInventoryAdjustmentResult.Deferred;
            var original = new BranchInventoryHistoricalAdjustment(pending.TenantId, pending.UserId,
                historical.Grant.ActivationId, historical.Grant.DeviceId, pending.DatabaseInstanceId, pending.BranchId,
                pending.StockLocationId, pending.IdempotencyKey, pending.Payload, pending.PayloadSha256,
                historical.Stage.Revision, historical.Stage.TrustedStagedAt, historical.Grant);
            var mapping = new BranchInventoryAdjustmentBatchMapping(pending.TenantId, pending.DatabaseInstanceId,
                pending.BranchId, pending.StockLocationId, pending.IdempotencyKey, pending.PayloadSha256, link.ServerProductBatchId);
            var bridge = new CapturedBridge(pending, original, mapping, factory, inventoryAuthority,
                transport, receipts, transientSessionBearer);
            return await new BranchInventoryAdjustmentCoordinator(current, bridge, receipts)
                .ProcessAsync(pending.IdempotencyKey, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is CloudSyncAuthorizationException or CloudSyncTransportException or HttpRequestException or
            CryptographicException or UnauthorizedAccessException or InvalidOperationException or JsonException)
        {
            return BranchInventoryAdjustmentResult.Deferred;
        }
    }

    private static string? ReadBatchId(string payload)
    {
        using var json = JsonDocument.Parse(payload, new JsonDocumentOptions { MaxDepth = 2 });
        if (json.RootElement.ValueKind != JsonValueKind.Object) return null;
        string? id = null;
        foreach (var field in json.RootElement.EnumerateObject())
        {
            if (field.Name != "local_product_batch_id") continue;
            if (id is not null || field.Value.ValueKind != JsonValueKind.String) return null;
            id = field.Value.GetString();
        }
        return id is { Length: > 0 and <= 36 } ? id : null;
    }

    private sealed class CapturedBridge(
        BranchInventoryPendingAdjustment pending, BranchInventoryHistoricalAdjustment original,
        BranchInventoryAdjustmentBatchMapping mapping, IDbContextFactory<PharmacyDbContext> factory,
        IBranchInventoryWriteAuthority inventoryAuthority, BranchInventoryAdjustmentScopedTransport transport,
        DesktopBranchAdjustmentAcceptanceVerifier verifier, Func<BranchInventoryAdjustmentOnlineContext, string> bearer)
        : IBranchInventoryAdjustmentBridge
    {
        public BranchInventoryHistoricalAdjustment? ReadProtectedHistoricalAdjustment(string idempotencyKey) =>
            idempotencyKey == original.IdempotencyKey ? original : null;

        public BranchInventoryAdjustmentBatchMapping? ResolveExactBatch(BranchInventoryHistoricalAdjustment input) =>
            input == original ? mapping : null;

        public Task<BranchInventoryAdjustmentTransportResult?> BeginAuthenticatedSend(
            BranchInventoryAdjustmentOnlineContext context, BranchInventoryAdjustmentDispatch request, CancellationToken ct)
        {
            if (context.AccessStamp != pending.AccessStamp)
                throw new UnauthorizedAccessException("The adjustment scope changed before sending.");
            return transport.BeginSendAsync(bearer(context), context, request, ct);
        }

        public async Task<BranchInventoryAdjustmentResult> CommitVerifiedAsync(BranchInventoryAdjustmentOnlineContext context,
            BranchInventoryHistoricalAdjustment captured, VerifiedBranchAdjustmentAcceptance accepted,
            string receipt, CancellationToken ct)
        {
            if (captured != original || context.AccessStamp != pending.AccessStamp ||
                accepted.ServerProductBatchId != mapping.ServerProductBatchId)
                return BranchInventoryAdjustmentResult.Deferred;

            var expectation = new BranchAdjustmentAcceptanceExpectation(pending.DatabaseInstanceId, pending.BranchId,
                pending.StockLocationId, mapping.ServerProductBatchId, pending.IdempotencyKey, accepted.LocalId,
                pending.PayloadSha256, original.StagingRevision, original.StagedAt);
            var guard = new ReceiptGuard(verifier, expectation, original, context);
            var queue = new BranchInventoryPendingAdjustments(factory, inventoryAuthority, guard);
            var result = await queue.AcknowledgeAsync(pending, receipt, ct).ConfigureAwait(false);
            return result == BranchInventoryPendingAckResult.Acknowledged
                ? BranchInventoryAdjustmentResult.Acknowledged : BranchInventoryAdjustmentResult.AlreadyAcknowledged;
        }
    }

    private sealed class DenyReceipt : IBranchInventoryPendingAcceptanceVerifier
    {
        public BranchInventoryPendingAcceptance VerifyAccepted(string evidence) =>
            throw new UnauthorizedAccessException("This adjustment queue only reads historical evidence.");
    }

    private sealed class ReceiptGuard(DesktopBranchAdjustmentAcceptanceVerifier verifier,
        BranchAdjustmentAcceptanceExpectation expectation, BranchInventoryHistoricalAdjustment original,
        BranchInventoryAdjustmentOnlineContext context) : IBranchInventoryPendingAcceptanceVerifier
    {
        public BranchInventoryPendingAcceptance VerifyAccepted(string evidence)
        {
            var result = verifier.Verify(evidence, expectation, original.HistoricalGrant,
                context.FreshGrant, context.Session, context.TrustedNow);
            return new(result.TenantId, result.DatabaseInstanceId, result.UserId, result.BranchId,
                result.StockLocationId, result.IdempotencyKey, result.OriginalPayloadSha256,
                result.ServerProductBatchId, result.Identity.AcceptanceId);
        }
    }
}
