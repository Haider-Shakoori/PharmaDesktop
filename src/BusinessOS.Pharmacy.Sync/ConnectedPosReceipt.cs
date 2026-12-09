using System.Globalization;
using System.Text.Json;
using BusinessOS.Pharmacy.Application.Abstractions.Sync;

namespace BusinessOS.Pharmacy.Sync;

public sealed record ConnectedReceiptLine(string Description, decimal Quantity, decimal UnitPrice, decimal Total);
public sealed record ConnectedPosReceipt(string Number, DateOnly BusinessDate, string Customer, decimal Total, decimal Paid, decimal Due,
    IReadOnlyList<ConnectedReceiptLine> Lines)
{
    internal static ConnectedPosReceipt Parse(JsonElement data, BranchSyncScope scope, string location, string sale, string key)
    {
        static InvalidOperationException Invalid() => new("Invalid confirmed sale receipt.");
        static void Unique(JsonElement e)
        {
            if (e.ValueKind != JsonValueKind.Object || e.EnumerateObject().Select(x => x.Name).Distinct(StringComparer.Ordinal).Count() != e.EnumerateObject().Count())
                throw Invalid();
        }
        static string Text(JsonElement e, string name, bool optional = false)
        {
            var f = e.GetProperty(name);
            if (optional && f.ValueKind == JsonValueKind.Null) return "";
            var s = f.GetString();
            if (s is null || (!optional && string.IsNullOrWhiteSpace(s)) || s.Length > 512 || s.Any(char.IsControl)) throw Invalid();
            return s;
        }
        static decimal Money(JsonElement e, string name)
        {
            if (!decimal.TryParse(Text(e, name), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var n) ||
                n < 0 || n > 999999999999m || decimal.Round(n, 4) != n) throw Invalid();
            return n;
        }
        Unique(data);
        if (!scope.IncludesLocation(location) || data.GetProperty("schema_version").GetInt32() != 1 || Text(data, "tenant_id") != scope.TenantId ||
            Text(data, "user_id") != scope.UserId || Text(data, "branch_id") != scope.BranchId || Text(data, "stock_location_id") != location ||
            Text(data, "scope_revision") != scope.Revision || Text(data, "sale_id") != sale || Text(data, "idempotency_key") != key ||
            Text(data, "currency") != "AFN" || !DateOnly.TryParseExact(Text(data, "business_date"), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            throw Invalid();
        var total = Money(data, "total");
        var paid = Money(data, "paid");
        var due = Money(data, "due");
        if (total <= 0 || paid + due != total) throw Invalid();
        var rows = data.GetProperty("lines");
        if (rows.GetArrayLength() is < 1 or > 50) throw Invalid();
        var lines = new List<ConnectedReceiptLine>();
        foreach (var row in rows.EnumerateArray())
        {
            Unique(row);
            var quantity = Money(row, "quantity");
            if (quantity <= 0) throw Invalid();
            lines.Add(new(Text(row, "description"), quantity, Money(row, "unit_price"), Money(row, "line_total")));
        }
        if (lines.Sum(x => x.Total) != total) throw Invalid();
        return new(Text(data, "sale_number"), day, Text(data, "customer_name", true), total, paid, due, lines);
    }
}
