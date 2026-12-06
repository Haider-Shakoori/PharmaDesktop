using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using BusinessOS.Pharmacy.Domain.Authentication;
using BusinessOS.Pharmacy.Licensing;

namespace BusinessOS.Pharmacy.Sync;

// Loaded from protected historical evidence for these exact bytes, not minted from current
// permissions. Existing queue rows lacking this evidence deliberately remain unreleased.
public sealed record BranchInventoryHistoricalAdjustment(
    string TenantId, string UserId, string ActivationId, string DeviceId, Guid DatabaseInstanceId,
    string BranchId, string StockLocationId, string IdempotencyKey, string OriginalPayload,
    string OriginalPayloadSha256, string StagingRevision, DateTimeOffset StagedAt,
    VerifiedOfflineBranchGrant HistoricalGrant, BranchAdjustmentAcceptanceIdentity? PreviouslyVerifiedAcceptance = null)
{
    public override string ToString() => "[Protected staged branch adjustment]";
}

public sealed record BranchInventoryAdjustmentBatchMapping(
    string TenantId, Guid DatabaseInstanceId, string BranchId, string StockLocationId,
    string IdempotencyKey, string OriginalPayloadSha256, string ServerProductBatchId);

public sealed record BranchInventoryAdjustmentOnlineContext(
    Guid VerifiedDatabaseInstanceId, Guid AccessStamp, UserSessionSnapshot Session,
    VerifiedOfflineBranchGrant FreshGrant, DateTimeOffset TrustedNow);

public sealed record BranchInventoryAdjustmentDispatch(
    string TenantId, string UserId, string ActivationId, string DeviceId, Guid DatabaseInstanceId,
    string BranchId, string StockLocationId, string IdempotencyKey, string LocalId,
    string OriginalPayloadSha256, string StagingRevision, string CurrentRevision, string ServerProductBatchId,
    string PayloadJson)
{
    public const string Operation = "inventory.adjusted";
    public const string Protocol = "branch_inventory_adjustment_v1";
    public override string ToString() => "[Scoped branch adjustment request]";
}

public sealed record BranchInventoryAdjustmentTransportResult(
    string LocalId, string IdempotencyKey, string AcceptanceId, string ServerId, string Receipt)
{
    public override string ToString() => "[Opaque adjustment receipt]";
}

public enum BranchInventoryAdjustmentResult { UnsupportedPending, Deferred, Acknowledged, AlreadyAcknowledged }

// All adapters are explicit, default-off and unregistered. The authority must acquire the mutex
// for session/grant/selection changes, capture the current signed session and signed online grant
// and invoke the callback synchronously under that mutex exactly once.
public interface IBranchInventoryAdjustmentAuthority
{
    T WithCurrent<T>(Func<BranchInventoryAdjustmentOnlineContext, T> callback);
}

public interface IBranchInventoryAdjustmentBridge
{
    BranchInventoryHistoricalAdjustment? ReadProtectedHistoricalAdjustment(string idempotencyKey);

    // Must be authenticated, durable and unique for this exact pending row and local batch identity,
    // not derived from medicine code, batch number or an unverified request value.
    BranchInventoryAdjustmentBatchMapping? ResolveExactBatch(BranchInventoryHistoricalAdjustment pending);

    // Starts a branch-only authenticated dispatch against this exact context under the authority fence.
    // Do not queue a later unguarded send or retry using a different context. No unscoped transport.
    Task<BranchInventoryAdjustmentTransportResult?> BeginAuthenticatedSend(
        BranchInventoryAdjustmentOnlineContext context, BranchInventoryAdjustmentDispatch request, CancellationToken ct);

    // Begins under the authority fence, then rechecks the captured generation in the local transaction
    // before it records the receipt. The authority lock must not be held across an await.
    Task<BranchInventoryAdjustmentResult> CommitVerifiedAsync(
        BranchInventoryAdjustmentOnlineContext context, BranchInventoryHistoricalAdjustment original,
        VerifiedBranchAdjustmentAcceptance accepted, string receipt, CancellationToken ct);
}

public sealed class BranchInventoryAdjustmentCoordinator(
    IBranchInventoryAdjustmentAuthority authority, IBranchInventoryAdjustmentBridge bridge,
    DesktopBranchAdjustmentAcceptanceVerifier verifier)
{
    public async Task<BranchInventoryAdjustmentResult> ProcessAsync(string idempotencyKey, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);
        ct.ThrowIfCancellationRequested();

        try
        {
            // Loading and mapping are local only. No operational payload crosses the network
            // until evidence, exact mapping and current authorization have all been checked.
            var pending = bridge.ReadProtectedHistoricalAdjustment(idempotencyKey);
            if (pending is null || pending.IdempotencyKey != idempotencyKey ||
                !TryDecode(pending, out var local, out var quantity, out var reasonCode, out var reason))
                return BranchInventoryAdjustmentResult.UnsupportedPending;
            var mapping = bridge.ResolveExactBatch(pending);
            if (mapping is null || !ExactMapping(pending, mapping))
                return BranchInventoryAdjustmentResult.UnsupportedPending;

            var initiated = authority.WithCurrent<(Task<BranchInventoryAdjustmentTransportResult?> Send, Guid Stamp, string Revision)?>(context =>
            {
                if (!Allows(pending, context)) return null;
                ct.ThrowIfCancellationRequested();
                var request = new BranchInventoryAdjustmentDispatch(pending.TenantId, pending.UserId, pending.ActivationId,
                    pending.DeviceId, pending.DatabaseInstanceId, pending.BranchId, pending.StockLocationId, idempotencyKey,
                    local, pending.OriginalPayloadSha256, pending.StagingRevision, context.FreshGrant.Revision,
                    mapping.ServerProductBatchId, JsonSerializer.Serialize(new
                    {
                        protocol = BranchInventoryAdjustmentDispatch.Protocol,
                        tenant_id = pending.TenantId,
                        actor_user_id = pending.UserId,
                        branch_id = pending.BranchId,
                        stock_location_id = pending.StockLocationId,
                        server_product_batch_id = mapping.ServerProductBatchId,
                        local_id = local,
                        idempotency_key = idempotencyKey,
                        database_instance_id = pending.DatabaseInstanceId.ToString("D"),
                        original_payload_sha256 = pending.OriginalPayloadSha256,
                        quantity_delta = quantity,
                        reason_code = reasonCode,
                        reason
                    }));
                return (bridge.BeginAuthenticatedSend(context, request, ct), context.AccessStamp, context.FreshGrant.Revision);
            });
            if (initiated is null) return BranchInventoryAdjustmentResult.Deferred;
            var sent = initiated.Value;
            var response = await sent.Send.ConfigureAwait(false);
            if (response is null || response.LocalId != local || response.IdempotencyKey != idempotencyKey)
                return BranchInventoryAdjustmentResult.Deferred;

            var committing = authority.WithCurrent<Task<BranchInventoryAdjustmentResult>?>(context =>
            {
                ct.ThrowIfCancellationRequested();
                if (context.AccessStamp != sent.Stamp || context.FreshGrant.Revision != sent.Revision ||
                    !Allows(pending, context))
                    return null;
                var binding = new BranchAdjustmentAcceptanceExpectation(pending.DatabaseInstanceId, pending.BranchId,
                    pending.StockLocationId, mapping.ServerProductBatchId, idempotencyKey, local,
                    pending.OriginalPayloadSha256, pending.StagingRevision, pending.StagedAt);
                var accepted = verifier.Verify(response.Receipt, binding, pending.HistoricalGrant,
                    context.FreshGrant, context.Session, context.TrustedNow, pending.PreviouslyVerifiedAcceptance);
                if (accepted.Identity.AcceptanceId != response.AcceptanceId || accepted.Identity.ServerId != response.ServerId)
                    return null;
                return bridge.CommitVerifiedAsync(context, pending, accepted, response.Receipt, ct);
            });
            return committing is null ? BranchInventoryAdjustmentResult.Deferred : await committing.ConfigureAwait(false);
        }
        catch (Exception e) when (e is UnauthorizedAccessException or CryptographicException or HttpRequestException or
            CloudSyncAuthorizationException or CloudSyncTransportException)
        {
            // A mid-flight request may have committed; reconcile using the untouched original key.
            // Do not interpret a missing receipt as proof no server write occurred.
            return BranchInventoryAdjustmentResult.Deferred;
        }
    }

    private static bool Allows(BranchInventoryHistoricalAdjustment p, BranchInventoryAdjustmentOnlineContext c)
    {
        var session = c.Session;
        var now = c.TrustedNow;
        var staged = p.HistoricalGrant;
        var current = c.FreshGrant;
        return p.DatabaseInstanceId != Guid.Empty && c.VerifiedDatabaseInstanceId == p.DatabaseInstanceId &&
            c.AccessStamp != Guid.Empty && session.TenantId == p.TenantId && session.UserId == p.UserId &&
            session.ActivationId == p.ActivationId && session.DeviceId == p.DeviceId &&
            session.IssuedAt <= now && session.ExpiresAt > now &&
            session.Permissions.Contains("inventory.adjust", StringComparer.Ordinal) &&
            p.StagingRevision == staged.Revision && LowerHex(p.StagingRevision) && LowerHex(current.Revision) &&
            (p.StagingRevision == current.Revision || p.PreviouslyVerifiedAcceptance is not null) &&
            p.StagedAt >= staged.IssuedAt && p.StagedAt < staged.ExpiresAt && p.StagedAt <= now &&
            current.IssuedAt >= session.IssuedAt && current.IssuedAt <= now &&
            now - current.IssuedAt <= TimeSpan.FromMinutes(5) && current.ExpiresAt > now &&
            current.ExpiresAt <= session.ExpiresAt && ExactScope(p, staged) && ExactScope(p, current);
    }

    private static bool ExactScope(BranchInventoryHistoricalAdjustment p, VerifiedOfflineBranchGrant grant) =>
        grant.TenantId == p.TenantId && grant.UserId > 0 &&
        grant.UserId.ToString(CultureInfo.InvariantCulture) == p.UserId &&
        grant.ActivationId == p.ActivationId && grant.DeviceId == p.DeviceId &&
        grant.BranchIds.Contains(p.BranchId, StringComparer.Ordinal) &&
        grant.LocationBranches.Any(pair => pair.Key == p.StockLocationId && pair.Value == p.BranchId) &&
        grant.Permissions.Contains("inventory.adjust", StringComparer.Ordinal);

    private static bool ExactMapping(BranchInventoryHistoricalAdjustment p, BranchInventoryAdjustmentBatchMapping m) =>
        p.TenantId == m.TenantId && p.DatabaseInstanceId == m.DatabaseInstanceId && p.BranchId == m.BranchId &&
        p.StockLocationId == m.StockLocationId && p.IdempotencyKey == m.IdempotencyKey &&
        p.OriginalPayloadSha256 == m.OriginalPayloadSha256 && m.ServerProductBatchId is { Length: 26 } id &&
        id[0] is >= '0' and <= '7' && (id.All(x => "0123456789ABCDEFGHJKMNPQRSTVWXYZ".Contains(x)) ||
            id.All(x => "0123456789abcdefghjkmnpqrstvwxyz".Contains(x)));

    private static bool TryDecode(BranchInventoryHistoricalAdjustment p, out string local,
        out string quantity, out string reasonCode, out string reason)
    {
        local = quantity = reasonCode = reason = "";
        if (p.OriginalPayload is not { Length: > 0 and <= 8192 } ||
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(p.OriginalPayload))) != p.OriginalPayloadSha256)
            return false;
        try
        {
            using var doc = JsonDocument.Parse(p.OriginalPayload, new JsonDocumentOptions { MaxDepth = 2 });
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
            var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var prop in doc.RootElement.EnumerateObject())
                if (!fields.TryAdd(prop.Name, prop.Value)) return false;
            string Text(string key) => fields.TryGetValue(key, out var value) &&
                value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
            local = Text("local_id");
            quantity = Text("quantity_delta");
            reasonCode = Text("reason_code");
            reason = Text("reason");
            return Guid.TryParseExact(local, "D", out var localGuid) && localGuid != Guid.Empty &&
                p.IdempotencyKey == $"inventory-adjustment:{local}:posted" &&
                Text("idempotency_key") == p.IdempotencyKey && Text("branch_id") == p.BranchId &&
                Text("stock_location_id") == p.StockLocationId &&
                quantity.Length is > 0 and <= 15 && Regex.IsMatch(quantity, @"\A-?[0-9]{1,9}(?:\.[0-9]{1,4})?\z") &&
                decimal.TryParse(quantity, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                    CultureInfo.InvariantCulture, out var delta) && delta != 0 &&
                reasonCode.Length is > 0 and <= 50 && Regex.IsMatch(reasonCode, @"\A[a-z0-9][a-z0-9_-]{0,49}\z") &&
                !string.IsNullOrWhiteSpace(reason) && reason.Trim().Length <= 500;
        }
        catch (JsonException) { return false; }
    }

    private static bool LowerHex(string value) => value is { Length: 64 } &&
        value.All(x => x is >= '0' and <= '9' or >= 'a' and <= 'f');
}
