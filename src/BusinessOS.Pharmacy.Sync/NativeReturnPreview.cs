using System.Globalization;
using System.Text.Json;

namespace BusinessOS.Pharmacy.Sync;

public sealed record NativeReturnInput(string Order, string Invoice, string Supplier, string ReceiptLine,
    string Batch, string Location, decimal Quantity, bool RefundableLanded)
{
    public Dictionary<string, object?> ToPayload(DateOnly day)
    {
        if (new[] { Order, Invoice, Supplier, ReceiptLine, Batch, Location }.Any(x =>
            string.IsNullOrWhiteSpace(x) || x.Length > 64 || x != x.Trim()) ||
            Quantity <= 0m || Quantity > 999999999999m || decimal.Round(Quantity, 4) != Quantity)
            throw new ArgumentException("Exact purchase identities and return quantity are required.");
        return new()
        {
            ["order_id"] = Order, ["invoice_id"] = Invoice, ["supplier_id"] = Supplier,
            ["receipt_line_id"] = ReceiptLine, ["batch_id"] = Batch, ["location_id"] = Location,
            ["quantity"] = Quantity.ToString("0.0000", CultureInfo.InvariantCulture),
            ["landed_cost_treatment"] = RefundableLanded ? "refundable" : "non_refundable",
            ["business_date"] = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
        };
    }
}

public sealed record NativeReturnPreview(NativeReturnInput Input, string TenantId, string UserId, string Revision,
    DateOnly BusinessDate, decimal Available, decimal Total, decimal Paid, decimal Due,
    decimal Credit, decimal InventoryValue, decimal Refund, decimal RetainedLanded,
    decimal RevisedTotal, decimal RevisedPaid, decimal RevisedDue)
{
    public static NativeReturnPreview Parse(NativeDesktopScope scope, NativeReturnInput input, JsonElement data)
    {
        decimal Amount(string key)
        {
            var value = data.GetProperty(key).GetString();
            if (!decimal.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var amount) ||
                amount < 0m || amount > 999999999999m || value != amount.ToString("0.0000", CultureInfo.InvariantCulture))
                throw new InvalidOperationException("Server returned an invalid four-decimal amount.");
            return amount;
        }
        if (scope.BusinessDate is not { } day || data.GetProperty("scope_revision").GetString() != scope.Revision ||
            data.GetProperty("business_date").GetString() != day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
            throw new InvalidOperationException("Return preview scope or business date changed.");
        var p = new NativeReturnPreview(input, scope.TenantId, scope.UserId, scope.Revision, day,
            Amount("expected_quantity"), Amount("expected_total"), Amount("expected_paid"), Amount("expected_due"),
            Amount("expected_credit"), Amount("expected_inventory_value"), Amount("confirmed_refund"),
            Amount("retained_landed"), Amount("revised_total"), Amount("revised_paid"), Amount("revised_due"));
        if (input.Quantity > p.Available || p.Total - p.Paid != p.Due ||
            p.InventoryValue - p.RetainedLanded != p.Credit || p.Credit <= 0m ||
            p.Refund != Math.Max(0m, p.Credit - p.Due) ||
            p.RevisedTotal != p.Total - p.Credit || p.RevisedPaid != p.Paid - p.Refund ||
            p.RevisedDue != p.RevisedTotal - p.RevisedPaid)
            throw new InvalidOperationException("Server return amounts require reconciliation.");
        return p;
    }
}
