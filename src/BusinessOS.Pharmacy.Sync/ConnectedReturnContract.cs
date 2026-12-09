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

public sealed record ConnectedCorrectionOriginal(DateOnly BusinessDate, decimal Total, IReadOnlyList<string> ReceiptIds);
public sealed record ConnectedCorrectionChoice(string Id, string Number, decimal Total)
{
    public string Label => $"{Number} · {Total:0.####} AFN";
}
public sealed record ConnectedCorrectionDraft(DateOnly BusinessDate, NativeCorrectionDraft Draft);

public sealed record ConnectedCorrectionMedicineResults(IReadOnlyList<NativeCorrectionMedicine> Medicines, bool HasMore);

public sealed record ConnectedPurchaseChoice(string Id, string Name, string Code, string Unit, bool ExpiryRequired)
{
    public string Label => $"{Name} · {Code} {Unit}";
}
public sealed record ConnectedPurchaseChoices(DateOnly BusinessDate, IReadOnlyList<ConnectedPurchaseChoice> Items, bool HasMore);

public sealed record ConnectedSettlementInvoice(string Id, string Number, string PartyId, string PartyName, decimal Due)
{
    public string Label => $"{Number} · {PartyName} · {Due:0.####} AFN";
}
public sealed record ConnectedSettlementChoices(DateOnly BusinessDate, IReadOnlyList<ConnectedSettlementInvoice> Items, bool HasMore);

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
    internal static ConnectedSettlementChoices SettlementChoices(JsonElement e, BranchSyncScope scope, string location, string kind)
    {
        var day = Identity(e, scope, location);
        if (Text(e, "kind") != kind) throw Denied();
        var rows = e.GetProperty("items");
        if (rows.GetArrayLength() > 50) throw Denied();
        var items = new List<ConnectedSettlementInvoice>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in rows.EnumerateArray())
        {
            Unique(row);
            var id = Text(row, "id");
            var due = Money(row, "due");
            if (!ids.Add(id) || due <= 0) throw Denied();
            items.Add(new(id, Text(row, "number"), Text(row, "party_id"), Text(row, "party_name"), due));
        }
        return new(day, items, e.GetProperty("has_more").GetBoolean());
    }

    internal static ConnectedPurchaseChoices PurchaseChoices(JsonElement e, BranchSyncScope scope, string location, string kind)
    {
        var day = Identity(e, scope, location);
        if (Text(e, "kind") != kind) throw Denied();
        var rows = e.GetProperty("items");
        if (rows.GetArrayLength() > 50) throw Denied();
        var items = new List<ConnectedPurchaseChoice>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in rows.EnumerateArray())
        {
            Unique(row);
            var id = Text(row, "id");
            if (!ids.Add(id)) throw Denied();
            items.Add(new(id, Text(row, "name"), Text(row, "code"), Text(row, "unit", true), row.GetProperty("expiry_required").GetBoolean()));
        }
        return new(day, items, e.GetProperty("has_more").GetBoolean());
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
    internal static ConnectedCorrectionOriginal CorrectionOriginal(JsonElement e, BranchSyncScope scope, string location, ConnectedPurchaseInvoice invoice)
    {
        var day = Identity(e, scope, location);
        var original = e.GetProperty("original");
        Unique(original);
        if (Text(original, "invoice_id") != invoice.Id || Text(original, "order_id") != invoice.OrderId ||
            Text(original, "supplier_id") != invoice.SupplierId) throw Denied();
        var total = Money(original, "total");
        var ids = original.GetProperty("receipt_ids");
        if (total <= 0 || ids.GetArrayLength() is < 1 or > 250) throw Denied();
        var receipts = ids.EnumerateArray().Select(x => x.GetString() ?? throw Denied()).ToArray();
        if (receipts.Any(x => string.IsNullOrWhiteSpace(x) || x.Length > 64 || x.Any(char.IsControl)) ||
            receipts.Distinct(StringComparer.Ordinal).Count() != receipts.Length || !receipts.Contains(invoice.ReceiptId, StringComparer.Ordinal))
            throw Denied();
        return new(day, total, receipts);
    }

    internal static IReadOnlyList<ConnectedCorrectionChoice> CorrectionChoices(JsonElement e, BranchSyncScope scope, string location)
    {
        _ = Identity(e, scope, location);
        var rows = e.GetProperty("drafts");
        if (rows.GetArrayLength() > 50) throw Denied();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var choices = new List<ConnectedCorrectionChoice>();
        foreach (var row in rows.EnumerateArray())
        {
            Unique(row);
            var id = Text(row, "id");
            var number = Text(row, "number");
            if (!seen.Add(id) || !number.StartsWith("PO-COR-", StringComparison.Ordinal)) throw Denied();
            choices.Add(new(id, number, Money(row, "total")));
        }
        return choices;
    }

    internal static ConnectedCorrectionDraft CorrectionDraft(JsonElement e, BranchSyncScope scope, string location, string expectedId)
    {
        var day = Identity(e, scope, location);
        var draft = e.GetProperty("draft");
        Unique(draft);
        var id = Text(draft, "id");
        var number = Text(draft, "number");
        if (id != expectedId || !number.StartsWith("PO-COR-", StringComparison.Ordinal)) throw Denied();
        var rows = draft.GetProperty("lines");
        if (rows.GetArrayLength() is < 1 or > 250) throw Denied();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var lines = new List<NativeCorrectionDraftLine>();
        foreach (var row in rows.EnumerateArray())
        {
            Unique(row);
            var line = Text(row, "id");
            var quantity = Money(row, "ordered_quantity");
            if (!seen.Add(line) || quantity <= 0) throw Denied();
            lines.Add(new(line, Text(row, "medicine_id"), Text(row, "description", true), quantity, Money(row, "unit_cost"),
                Money(row, "discount_amount"), Money(row, "landed_cost_allocated")));
        }
        return new(day, new NativeCorrectionDraft(id, number, location, Money(draft, "total"), lines));
    }

    internal static ConnectedCorrectionMedicineResults CorrectionMedicines(JsonElement e, BranchSyncScope scope, string location, string draft)
    {
        _ = Identity(e, scope, location);
        if (Text(e, "draft_id") != draft) throw Denied();
        var rows = e.GetProperty("medicines");
        if (rows.GetArrayLength() > 50) throw Denied();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var medicines = new List<NativeCorrectionMedicine>();
        foreach (var row in rows.EnumerateArray())
        {
            Unique(row);
            var id = Text(row, "id");
            if (!ids.Add(id)) throw Denied();
            var code = Text(row, "code");
            medicines.Add(new(id, Text(row, "name") + " (" + code + ")", Text(row, "strength", true)));
        }
        return new(medicines, e.GetProperty("has_more").GetBoolean());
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
