using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using BusinessOS.Pharmacy.Application.Abstractions.Sync;

namespace BusinessOS.Pharmacy.Sync;

/// <summary>
/// Exact server references only. The caller must retain this immutable request
/// before I/O and refresh stock and invoices after an accepted acknowledgement.
/// This is not a local stock mutation or an offline posting authorization.
/// </summary>
public sealed class NativePurchaseCommand
{
    private NativePurchaseCommand(string revision, CloudSyncOutboxItem item)
    {
        ScopeRevision = revision;
        Event = item;
    }

    public static NativePurchaseCommand Restore(CloudSyncOutboxItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        using var json = JsonDocument.Parse(item.PayloadJson);
        var payload = json.RootElement;
        var revision = payload.GetProperty("scope_revision").GetString();
        if (revision is null || !Regex.IsMatch(revision, "^[a-f0-9]{64}$") ||
            item.EventType is not ("purchase.return.v1" or "purchase.correction.v1") ||
            !Guid.TryParse(item.IdempotencyKey, out var key) || key == Guid.Empty ||
            payload.GetProperty("actor_id").GetString() != item.ActorUserId ||
            payload.GetProperty("idempotency_key").GetString() != item.IdempotencyKey)
            throw new InvalidOperationException("Retained purchasing request requires reconciliation.");
        return new(revision, item);
    }

    public string ScopeRevision { get; }
    public CloudSyncOutboxItem Event { get; }

    public static NativePurchaseCommand Return(
        string tenant, string actor, string revision, Guid key, DateOnly day,
        string order, string invoice, string supplier, string receiptLine,
        string batch, string location, decimal quantity, decimal available,
        decimal total, decimal paid, decimal due, decimal credit, decimal inventoryValue,
        decimal confirmedRefund, bool refundableLanded, string settlementMethod,
        string? refundReference, string reason, DateTimeOffset createdAt)
    {
        if (quantity <= 0m || quantity > available || paid > total || total - paid != due ||
            credit <= 0m || credit > total || inventoryValue < credit ||
            confirmedRefund != Math.Max(0m, credit - due) ||
            settlementMethod is not ("cash" or "bank" or "credit") ||
            (confirmedRefund > 0m && string.IsNullOrWhiteSpace(refundReference)) ||
            refundReference?.Length > 160)
            throw new ArgumentException("Review the exact return quantity and confirmed supplier settlement.");
        var payload = Base(actor, revision, key, day, order, invoice, supplier, location, reason);
        payload.Add("receipt_line_id", Required(receiptLine));
        payload.Add("batch_id", Required(batch));
        payload.Add("quantity", Money(quantity));
        payload.Add("expected_quantity", Money(available));
        payload.Add("expected_total", Money(total));
        payload.Add("expected_paid", Money(paid));
        payload.Add("expected_due", Money(due));
        payload.Add("expected_credit", Money(credit));
        payload.Add("expected_inventory_value", Money(inventoryValue));
        payload.Add("confirmed_refund", Money(confirmedRefund));
        payload.Add("landed_cost_treatment", refundableLanded ? "refundable" : "non_refundable");
        payload.Add("settlement_method", settlementMethod);
        payload.Add("refund_reference", string.IsNullOrWhiteSpace(refundReference) ? null : refundReference.Trim());
        return Build(tenant, actor, revision, key, "purchase.return.v1", payload, createdAt);
    }

    public static NativePurchaseCommand Correction(
        string tenant, string actor, string revision, Guid key, DateOnly day,
        string order, string invoice, string supplier, string location,
        IReadOnlyList<string> receipts, decimal total, string reason, DateTimeOffset createdAt)
    {
        if (total <= 0m || receipts.Count is < 1 or > 250 ||
            receipts.Distinct(StringComparer.Ordinal).Count() != receipts.Count)
            throw new ArgumentException("Review the original posted receipts.");
        var payload = Base(actor, revision, key, day, order, invoice, supplier, location, reason);
        payload.Add("expected_total", Money(total));
        payload.Add("expected_receipt_ids", receipts.Select(Required).Order(StringComparer.Ordinal).ToArray());
        return Build(tenant, actor, revision, key, "purchase.correction.v1", payload, createdAt);
    }

    private static Dictionary<string, object?> Base(string actor, string revision, Guid key, DateOnly day,
        string order, string invoice, string supplier, string location, string reason)
    {
        if (key == Guid.Empty || !Regex.IsMatch(revision, "^[a-f0-9]{64}$") ||
            string.IsNullOrWhiteSpace(reason) || reason.Trim().Length > 200)
            throw new ArgumentException("Current scope, unique request and correction reason are required.");
        return new(StringComparer.Ordinal)
        {
            ["idempotency_key"] = key.ToString(),
            ["actor_id"] = Required(actor),
            ["scope_revision"] = revision,
            ["business_date"] = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["order_id"] = Required(order),
            ["invoice_id"] = Required(invoice),
            ["supplier_id"] = Required(supplier),
            ["location_id"] = Required(location),
            ["reason"] = reason.Trim()
        };
    }

    private static NativePurchaseCommand Build(string tenant, string actor, string revision, Guid key,
        string type, Dictionary<string, object?> payload, DateTimeOffset createdAt) =>
        new(revision, new CloudSyncOutboxItem(key.ToString(), Required(tenant), Required(actor), type,
            key.ToString(), JsonSerializer.Serialize(payload), 0, createdAt));

    private static string Required(string value) => string.IsNullOrWhiteSpace(value) || value.Length > 64 ||
        value.Trim() != value ? throw new ArgumentException("An exact server identity is required.") : value;

    private static string Money(decimal value) => value < 0m || value > 999999999999m ||
        decimal.Round(value, 4) != value
        ? throw new ArgumentException("Invalid four-decimal purchase amount.")
        : value.ToString("0.0000", CultureInfo.InvariantCulture);
}
