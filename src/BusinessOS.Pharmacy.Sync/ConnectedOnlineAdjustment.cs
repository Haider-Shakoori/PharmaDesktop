using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using BusinessOS.Pharmacy.Application.Abstractions.Sync;

namespace BusinessOS.Pharmacy.Sync;

/// <summary>Immutable online intent. No locally posted database adjustment or offline grant.</summary>
public static class ConnectedOnlineAdjustment
{
    public static CloudSyncOutboxItem Create(BranchSyncScope scope, string location, ConnectedStockBatch batch,
        decimal delta, string reasonCode, string reason, DateTimeOffset createdAt)
    {
        if (!scope.IncludesLocation(location) || scope.AccessStamp == Guid.Empty || batch.Status == "recalled" ||
            delta == 0 || Math.Abs(delta) > 999999999m || decimal.Round(delta, 4) != delta ||
            batch.Available < 0 || batch.Available + delta < 0 || string.IsNullOrWhiteSpace(reason) || reason.Trim().Length > 500 ||
            !System.Text.RegularExpressions.Regex.IsMatch(reasonCode, "^[a-z0-9][a-z0-9_-]{0,49}$"))
            throw new ArgumentException("Review adjustment quantity and reason.");
        var local = Guid.NewGuid().ToString("D");
        var key = $"connected-adjustment:{local}:posted";
        var original = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["protocol"] = "connected_online_adjustment_v1", ["tenant_id"] = scope.TenantId,
            ["actor_user_id"] = scope.UserId, ["branch_id"] = scope.BranchId,
            ["stock_location_id"] = location, ["server_product_batch_id"] = batch.Id,
            ["local_id"] = local, ["journal_instance_id"] = Guid.NewGuid().ToString("D"),
            ["scope_revision"] = scope.Revision, ["idempotency_key"] = key,
            ["expected_available"] = batch.Available.ToString("0.0000", CultureInfo.InvariantCulture),
            ["quantity_delta"] = delta.ToString("0.0000", CultureInfo.InvariantCulture),
            ["reason_code"] = reasonCode, ["reason"] = reason.Trim(),
        };
        original["original_payload_sha256"] = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(original)));
        return new(local, scope.TenantId, scope.UserId, "inventory.adjusted", key, JsonSerializer.Serialize(original), 0, createdAt);
    }
}
