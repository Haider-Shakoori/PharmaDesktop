using System.Globalization;
using System.Text.Json;

namespace BusinessOS.Pharmacy.Sync;

public sealed record NativePurchaseLocation(string Id, string Name, string Code)
{
    public string Label => $"{Name} ({Code})";
}

public sealed record NativeCorrectionMedicine(string Id, string Name, string? Strength)
{
    public string Label => string.Join(" ", new[] { Name, Strength }.Where(x => !string.IsNullOrWhiteSpace(x)));
}

public sealed record NativeCorrectionDraftLine(string Id, string MedicineId, string Description,
    decimal Quantity, decimal Cost, decimal Discount, decimal Landed,
    string? BatchNumber = null, DateOnly? ManufacturedAt = null, DateOnly? ExpiresAt = null, decimal? SalePrice = null);

public sealed record NativeCorrectionDraft(string Id, string Number, string Location, decimal Total,
    IReadOnlyList<NativeCorrectionDraftLine> ExpectedLines)
{
    public string Label => $"{Number} · {Total:N2} AFN";
}

public sealed record NativeCorrectionCandidate(string Order, string Number, string Invoice,
    string Supplier, string Location, IReadOnlyList<string> Receipts, decimal Total)
{
    public string Label => $"{Number} · {Total:N2} AFN";
}

public sealed record NativePurchaseReturnCandidate(string Order, string Number, string Invoice,
    string Supplier, string ReceiptLine, string Batch, string Location, string Medicine,
    string BatchNumber, decimal Available)
{
    public string Label => $"{Number} · {Medicine} · {BatchNumber} · {Available:N4}";
    public NativeReturnInput Input(decimal quantity, bool refundable) =>
        new(Order, Invoice, Supplier, ReceiptLine, Batch, Location, quantity, refundable);
}

/// <summary>Read-only selection candidates. Only the server preview and posting
/// endpoints establish eligibility and exact stock movement provenance.</summary>
public sealed record NativePurchasingSnapshot(string Revision, string Location,
    IReadOnlyList<NativeCorrectionCandidate> Corrections,
    IReadOnlyList<NativePurchaseReturnCandidate> Returns)
{
    public IReadOnlyList<NativeCorrectionDraft> Drafts { get; init; } = [];
    public IReadOnlyList<NativeCorrectionMedicine> Medicines { get; init; } = [];
    public DateOnly? BusinessDate { get; init; }
    public static NativePurchasingSnapshot Create(NativeDesktopScope scope, string location,
        IReadOnlyList<JsonElement> orders, IReadOnlyList<JsonElement> invoices,
        IReadOnlyList<JsonElement> receipts, IReadOnlyList<JsonElement> batches)
    {
        if (!scope.Locations.Contains(location))
            throw new InvalidOperationException("Stock location is not authorized.");
        static string? Text(JsonElement row, string key) =>
            row.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString() : null;
        static string Id(JsonElement row, string key) =>
            Text(row, key) is { Length: > 0 and <= 64 } value ? value
                : throw new InvalidOperationException("Missing server record identity.");
        static decimal Amount(JsonElement row, string key) =>
            decimal.TryParse(Text(row, key), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value)
                && value >= 0m && decimal.Round(value, 4) == value ? value
                : throw new InvalidOperationException("Invalid server purchasing amount.");

        var drafts = new List<NativeCorrectionDraft>();
        var corrections = new List<NativeCorrectionCandidate>();
        var returns = new List<NativePurchaseReturnCandidate>();
        foreach (var order in orders.Where(x => Text(x, "stock_location_id") == location))
        {
            var orderId = Id(order, "id");
            var supplier = Id(order, "supplier_id");
            var number = Text(order, "number") ?? orderId;
            if (Text(order, "currency") != "AFN") continue;
            if (scope.CorrectionEnabled && Text(order, "status") == "draft" &&
                number.StartsWith("PO-COR-", StringComparison.Ordinal) &&
                !receipts.Any(x => Text(x, "purchase_order_id") == orderId) &&
                !invoices.Any(x => Text(x, "purchase_order_id") == orderId))
            {
                var draftLines = order.GetProperty("lines").EnumerateArray().Select(line =>
                    new NativeCorrectionDraftLine(Id(line, "id"), Id(line, "medicine_id"),
                        Text(line, "description") ?? Id(line, "medicine_id"),
                        Amount(line, "ordered_quantity"), Amount(line, "unit_cost"),
                        Amount(line, "discount_amount"), Amount(line, "landed_cost_allocated"))).ToArray();
                if (draftLines.Length > 0)
                    drafts.Add(new(orderId, number, location, Amount(order, "grand_total"), draftLines));
                continue;
            }
            if (Text(order, "status") != "received") continue;
            var orderReceipts = receipts.Where(x => Text(x, "purchase_order_id") == orderId).ToArray();
            if (orderReceipts.Length == 0 || orderReceipts.Any(x =>
                Text(x, "stock_location_id") != location || Text(x, "supplier_id") != supplier)) continue;
            var orderInvoices = invoices.Where(x => Text(x, "purchase_order_id") == orderId &&
                Text(x, "supplier_id") == supplier && Text(x, "stock_location_id") == location &&
                Text(x, "currency") == "AFN").ToArray();
            var total = Amount(order, "grand_total");
            foreach (var invoice in orderInvoices)
            {
                var invoiceId = Id(invoice, "id");
                var receipt = orderReceipts.SingleOrDefault(x => Text(x, "id") == Text(invoice, "goods_receipt_id"));
                if (receipt.ValueKind != JsonValueKind.Object) continue;
                var receiptId = Id(receipt, "id");
                if (scope.CorrectionEnabled && orderInvoices.Length == 1 && total > 0m &&
                    Amount(invoice, "grand_total") == total && Amount(invoice, "paid_total") == 0m &&
                    Amount(invoice, "balance_due") == total && orderReceipts.All(x =>
                        Text(x, "inventory_posted_at") is not null))
                    corrections.Add(new(orderId, number, invoiceId, supplier, location,
                        orderReceipts.Select(x => Id(x, "id")).Order(StringComparer.Ordinal).ToArray(), total));
                if (!scope.ReturnEnabled || Text(receipt, "inventory_posted_at") is null) continue;
                foreach (var line in receipt.GetProperty("lines").EnumerateArray())
                {
                    var lineId = Id(line, "id");
                    var medicineId = Id(line, "medicine_id");
                    var orderLine = order.GetProperty("lines").EnumerateArray().SingleOrDefault(x =>
                        Text(x, "id") == Text(line, "purchase_order_line_id") && Text(x, "medicine_id") == medicineId);
                    if (orderLine.ValueKind != JsonValueKind.Object) continue;
                    var medicineLabel = Text(orderLine, "description") ?? medicineId;
                    var matching = batches.Where(x => Text(x, "stock_location_id") == location &&
                        Text(x, "goods_receipt_id") == receiptId && Text(x, "purchase_order_id") == orderId &&
                        Text(x, "supplier_id") == supplier && Text(x, "medicine_id") == medicineId &&
                        Text(x, "status") != "recalled" && Amount(x, "available_quantity") > 0m);
                    foreach (var batch in matching)
                        returns.Add(new(orderId, number, invoiceId, supplier, lineId, Id(batch, "id"),
                            location, medicineLabel, Text(batch, "batch_number") ?? "", Amount(batch, "available_quantity")));
                }
            }
        }
        return new(scope.Revision, location, corrections.AsReadOnly(), returns.AsReadOnly()) { Drafts = drafts.AsReadOnly() };
    }
}
