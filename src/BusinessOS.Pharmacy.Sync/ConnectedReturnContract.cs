using System.Globalization;
using System.Text.Json;
using BusinessOS.Pharmacy.Application.Abstractions.Sync;

namespace BusinessOS.Pharmacy.Sync;

public sealed record ConnectedReturnSource(string ReceiptLineId, string BatchId, string Medicine, string BatchNumber, decimal Available, decimal Received)
{
    public string Label => $"{Medicine} | {BatchNumber} | {Available:0.####}";
}
public sealed record ConnectedReturnQuote(DateOnly BusinessDate, decimal Available, decimal Total, decimal Paid, decimal Due,
    decimal Credit, decimal InventoryValue, decimal Refund, decimal RevisedDue);

internal static class ConnectedReturnContract
{
    private static CloudSyncAuthorizationException Denied() => new("The current purchase return evidence is unavailable.");
    private static void Unique(JsonElement e)
    {
        if (e.ValueKind != JsonValueKind.Object || e.EnumerateObject().Select(x => x.Name).Distinct(StringComparer.Ordinal).Count() != e.EnumerateObject().Count()) throw Denied();
    }
    private static string Text(JsonElement e, string name, bool optional = false)
    {
        var field = e.GetProperty(name);
        if (optional && field.ValueKind == JsonValueKind.Null) return "";
        var value = field.GetString();
        if (value is null || (!optional && string.IsNullOrWhiteSpace(value)) || value.Length > 512 || value.Any(char.IsControl)) throw Denied();
        return value;
    }
    private static decimal Money(JsonElement e, string name)
    {
        if (!decimal.TryParse(Text(e, name), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var n) ||
            n < 0 || n > 999999999999m || decimal.Round(n, 4) != n) throw Denied();
        return n;
    }
    private static DateOnly Identity(JsonElement e, BranchSyncScope scope, string location)
    {
        Unique(e);
        if (!scope.IncludesLocation(location) || e.GetProperty("schema_version").GetInt32() != 1 || Text(e, "tenant_id") != scope.TenantId ||
            Text(e, "user_id") != scope.UserId || Text(e, "branch_id") != scope.BranchId || Text(e, "stock_location_id") != location ||
            Text(e, "scope_revision") != scope.Revision ||
            !DateOnly.TryParseExact(Text(e, "business_date"), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)) throw Denied();
        return date;
    }
    internal static IReadOnlyList<ConnectedReturnSource> Sources(JsonElement e, BranchSyncScope scope, string location, ConnectedPurchaseInvoice invoice)
    {
        _ = Identity(e, scope, location);
        if (Text(e, "invoice_id") != invoice.Id || Text(e, "order_id") != invoice.OrderId || Text(e, "supplier_id") != invoice.SupplierId) throw Denied();
        var rows = e.GetProperty("sources");
        if (rows.GetArrayLength() > 250) throw Denied();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<ConnectedReturnSource>();
        foreach (var row in rows.EnumerateArray())
        {
            Unique(row);
            var line = Text(row, "receipt_line_id");
            if (!seen.Add(line)) throw Denied();
            result.Add(new(line, Text(row, "batch_id"), Text(row, "medicine", true), Text(row, "batch_number", true), Money(row, "available"), Money(row, "received")));
        }
        return result;
    }
    internal static ConnectedReturnQuote Quote(JsonElement e, BranchSyncScope scope, string location, decimal quantity)
    {
        var day = Identity(e, scope, location);
        var p = e.GetProperty("preview");
        Unique(p);
        var available = Money(p, "expected_quantity");
        var total = Money(p, "expected_total");
        var paid = Money(p, "expected_paid");
        var due = Money(p, "expected_due");
        var credit = Money(p, "expected_credit");
        var value = Money(p, "expected_inventory_value");
        var refund = Money(p, "confirmed_refund");
        var revisedDue = Money(p, "revised_due");
        if (Text(p, "business_date") != day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) || available < quantity || quantity <= 0 ||
            paid > total || total - paid != due || credit <= 0 || credit > total || value < credit || refund != Math.Max(0, credit - due) ||
            revisedDue != Math.Max(0, due - credit)) throw Denied();
        return new(day, available, total, paid, due, credit, value, refund, revisedDue);
    }
}
