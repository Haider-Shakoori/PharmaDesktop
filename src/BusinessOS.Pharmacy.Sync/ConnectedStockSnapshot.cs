using System.Globalization;
using System.Text.Json;
using BusinessOS.Pharmacy.Application.Abstractions.Sync;

namespace BusinessOS.Pharmacy.Sync;

public sealed record ConnectedStockBatch(string Id, string Medicine, string BatchNumber, string Status, decimal Available, string? ExpiresAt);
public sealed record ConnectedPurchaseInvoice(string Id, string Number, string OrderId, string ReceiptId, string SupplierId, string Status,
    string Currency, decimal Total, decimal Paid, decimal Due);

public sealed record ConnectedStockSnapshot(string LocationId, DateOnly BusinessDate, bool CanAdjust, bool CanManagePurchases,
    bool AdjustmentWriteEnabled, bool PurchaseWriteEnabled, bool BatchesHasMore, bool InvoicesHasMore,
    IReadOnlyList<ConnectedStockBatch> Batches, IReadOnlyList<ConnectedPurchaseInvoice> Invoices,
    bool WriteOffEnabled = false, bool CustomerSettlementEnabled = false, bool SupplierSettlementEnabled = false)
{
    internal static ConnectedStockSnapshot Parse(JsonElement data, BranchSyncScope scope, string location)
    {
        static CloudSyncAuthorizationException Denied() => new("Current branch stock review is unavailable.");
        static void Object(JsonElement value)
        {
            if (value.ValueKind != JsonValueKind.Object ||
                value.EnumerateObject().Select(x => x.Name).Distinct(StringComparer.Ordinal).Count() != value.EnumerateObject().Count())
                throw Denied();
        }
        static string Text(JsonElement element, string name, bool optional = false)
        {
            var field = element.GetProperty(name);
            if (optional && field.ValueKind == JsonValueKind.Null) return "";
            var value = field.GetString();
            if (value is null || (!optional && string.IsNullOrWhiteSpace(value)) || value.Length > 512 || value.Any(char.IsControl))
                throw Denied();
            return value;
        }
        static decimal Money(JsonElement element, string name)
        {
            if (!decimal.TryParse(Text(element, name), NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign,
                CultureInfo.InvariantCulture, out var value) || Math.Abs(value) > 999999999999m || decimal.Round(value, 4) != value)
                throw Denied();
            return value;
        }
        try
        {
            Object(data);
            if (data.GetProperty("schema_version").GetInt32() != 1 || Text(data, "tenant_id") != scope.TenantId ||
                Text(data, "user_id") != scope.UserId || Text(data, "branch_id") != scope.BranchId ||
                Text(data, "stock_location_id") != location || Text(data, "scope_revision") != scope.Revision ||
                !scope.IncludesLocation(location) ||
                !DateOnly.TryParseExact(Text(data, "business_date"), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                throw Denied();
            var adjust = data.GetProperty("can_adjust").GetBoolean();
            var purchase = data.GetProperty("can_manage_purchases").GetBoolean();
            var adjustWrite = data.GetProperty("adjustment_write_enabled").GetBoolean();
            var purchaseWrite = data.GetProperty("purchase_write_enabled").GetBoolean();
            var batches = data.GetProperty("batches");
            var invoices = data.GetProperty("invoices");
            if ((!adjust && (adjustWrite || batches.GetArrayLength() != 0)) ||
                (!purchase && (purchaseWrite || invoices.GetArrayLength() != 0)) ||
                (purchaseWrite && !adjust) || batches.GetArrayLength() > 50 || invoices.GetArrayLength() > 50)
                throw Denied();
            var batchIds = new HashSet<string>(StringComparer.Ordinal);
            var invoiceIds = new HashSet<string>(StringComparer.Ordinal);
            var batchRows = new List<ConnectedStockBatch>();
            var invoiceRows = new List<ConnectedPurchaseInvoice>();
            foreach (var row in batches.EnumerateArray())
            {
                Object(row);
                var id = Text(row, "id");
                if (!batchIds.Add(id)) throw Denied();
                var expiry = Text(row, "expires_at", true);
                if (expiry.Length > 0 && !DateOnly.TryParseExact(expiry, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)) throw Denied();
                batchRows.Add(new(id, Text(row, "medicine", true), Text(row, "batch_number", true), Text(row, "status"),
                    Money(row, "available"), expiry.Length == 0 ? null : expiry));
            }
            foreach (var row in invoices.EnumerateArray())
            {
                Object(row);
                var id = Text(row, "id");
                if (!invoiceIds.Add(id)) throw Denied();
                invoiceRows.Add(new(id, Text(row, "number"), Text(row, "order_id"), Text(row, "receipt_id"), Text(row, "supplier_id"),
                    Text(row, "status"), Text(row, "currency"), Money(row, "total"), Money(row, "paid"), Money(row, "due")));
            }
            return new(location, day, adjust, purchase, adjustWrite, purchaseWrite,
                data.GetProperty("batches_has_more").GetBoolean(), data.GetProperty("invoices_has_more").GetBoolean(), batchRows, invoiceRows,
                data.TryGetProperty("write_off_enabled", out var writeOff) && writeOff.GetBoolean() && adjust,
                data.TryGetProperty("customer_settlement_enabled", out var customerSettle) && customerSettle.GetBoolean(),
                data.TryGetProperty("supplier_settlement_enabled", out var supplierSettle) && supplierSettle.GetBoolean());
        }
        catch (Exception error) when (error is KeyNotFoundException or InvalidOperationException or ArgumentException or JsonException or FormatException or OverflowException)
        {
            throw Denied();
        }
    }
}
