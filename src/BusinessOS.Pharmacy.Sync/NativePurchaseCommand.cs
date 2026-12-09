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
            item.EventType is not ("purchase.return.v1" or "purchase.correction.v1" or "purchase.correction.complete.v1" or "connected.purchase.receive.v1" or "mobile.customer.payment" or "mobile.supplier.payment" or "mobile.inventory.write_off" or "mobile.branch.sale.return" or "connected.branch.transfer.request.v1" or "connected.branch.transfer.transition.v1" or "mobile.cashier.shift" or "mobile.branch.closing.transition" or "connected.expense.post.v1" or "connected.expense.reverse.v1" or "connected.settings.profile.v1") ||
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

    public static NativePurchaseCommand CompleteCorrection(
        string tenant, string actor, string revision, Guid key, DateOnly day,
        NativeCorrectionDraft draft, IReadOnlyList<NativeCorrectionDraftLine> lines,
        DateOnly dueDate, DateTimeOffset createdAt)
    {
        if (key == Guid.Empty || !Regex.IsMatch(revision, "^[a-f0-9]{64}$") ||
            dueDate < day || draft.ExpectedLines.Count is < 1 or > 250 || lines.Count is < 1 or > 250 ||
            lines.Select(x => x.MedicineId).Distinct(StringComparer.Ordinal).Count() != lines.Count)
            throw new ArgumentException("Review the corrected draft and supplier due date.");
        object Expected(NativeCorrectionDraftLine x) => new
        {
            id = Required(x.Id), medicine_id = Required(x.MedicineId),
            ordered_quantity = Money(x.Quantity), unit_cost = Money(x.Cost),
            discount_amount = Money(x.Discount), landed_cost_allocated = Money(x.Landed)
        };
        object Revised(NativeCorrectionDraftLine x)
        {
            if (x.Quantity <= 0m || x.Quantity > 999999999m || x.BatchNumber?.Length > 120 ||
                x.ManufacturedAt > day || (x.ManufacturedAt.HasValue && x.ExpiresAt.HasValue && x.ExpiresAt < x.ManufacturedAt))
                throw new ArgumentException("Review the replacement quantity and receipt dates.");
            return new
            {
                medicine_id = Required(x.MedicineId),
                ordered_quantity = Money(x.Quantity), unit_cost = Money(x.Cost),
                discount_amount = Money(x.Discount), landed_cost_allocated = Money(x.Landed),
                batch_number = x.BatchNumber, manufactured_at = x.ManufacturedAt?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                expires_at = x.ExpiresAt?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                sale_price = x.SalePrice.HasValue ? Money(x.SalePrice.Value) : null
            };
        }
        var payload = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["idempotency_key"] = key.ToString(), ["actor_id"] = Required(actor),
            ["scope_revision"] = revision, ["business_date"] = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["purchase_order_id"] = Required(draft.Id), ["stock_location_id"] = Required(draft.Location),
            ["expected_total"] = Money(draft.Total),
            ["expected_lines"] = draft.ExpectedLines.OrderBy(x => x.Id, StringComparer.Ordinal).Select(Expected).ToArray(),
            ["lines"] = lines.Select(Revised).ToArray(),
            ["due_date"] = dueDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
        };
        return Build(tenant, actor, revision, key, "purchase.correction.complete.v1", payload, createdAt);
    }

    public static NativePurchaseCommand Receive(string tenant, string actor, string revision, Guid key, DateOnly day,
        string location, string supplier, IReadOnlyList<NativeCorrectionDraftLine> lines, DateOnly dueDate, string? invoiceNumber,
        DateTimeOffset createdAt)
    {
        if (key == Guid.Empty || !Regex.IsMatch(revision, "^[a-f0-9]{64}$") || dueDate < day ||
            lines.Count is < 1 or > 50 || lines.Select(x => x.MedicineId).Distinct(StringComparer.Ordinal).Count() != lines.Count ||
            invoiceNumber?.Length > 80) throw new ArgumentException("Review purchase and supplier due date.");
        var total = lines.Sum(x => x.Quantity * x.Cost - x.Discount + x.Landed);
        if (total <= 0 || total > 999999999999m || decimal.Round(total, 4) != total) throw new ArgumentException("Invalid purchase total.");
        object Row(NativeCorrectionDraftLine x)
        {
            if (x.Quantity <= 0 || x.Quantity > 999999999m || x.Discount > x.Quantity * x.Cost ||
                x.BatchNumber?.Length > 120 || x.ManufacturedAt > day ||
                (x.ManufacturedAt.HasValue && x.ExpiresAt.HasValue && x.ExpiresAt < x.ManufacturedAt))
                throw new ArgumentException("Review quantity, discount and receipt dates.");
            return new {
                medicine_id = Required(x.MedicineId), ordered_quantity = Money(x.Quantity), unit_cost = Money(x.Cost),
                discount_amount = Money(x.Discount), landed_cost_allocated = Money(x.Landed),
                batch_number = x.BatchNumber, manufactured_at = x.ManufacturedAt?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                expires_at = x.ExpiresAt?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                sale_price = x.SalePrice.HasValue ? Money(x.SalePrice.Value) : null
            };
        }
        var payload = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["idempotency_key"] = key.ToString(), ["actor_id"] = Required(actor), ["scope_revision"] = revision,
            ["business_date"] = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["stock_location_id"] = Required(location), ["supplier_id"] = Required(supplier),
            ["due_date"] = dueDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["supplier_invoice_number"] = string.IsNullOrWhiteSpace(invoiceNumber) ? null : invoiceNumber.Trim(),
            ["expected_total"] = Money(total), ["lines"] = lines.Select(Row).ToArray()
        };
        return Build(tenant, actor, revision, key, "connected.purchase.receive.v1", payload, createdAt);
    }

    public static NativePurchaseCommand Settlement(string tenant, string actor, string revision, Guid key, DateOnly day,
        string location, bool supplier, ConnectedSettlementInvoice invoice, decimal amount, string method, string? reference, DateTimeOffset createdAt)
    {
        if (amount <= 0 || amount > invoice.Due || invoice.Due <= 0 ||
            !(supplier ? method is "cash" or "bank" or "hawala" or "other" : method is "cash" or "bank" or "mobile") ||
            reference?.Length > 160) throw new ArgumentException("Review payment amount and method.");
        var payload = ConnectedBase(actor, revision, key, location);
        payload["invoice_id"] = Required(invoice.Id);
        payload["party_id"] = Required(invoice.PartyId);
        payload["amount"] = Money(amount);
        payload["expected_balance"] = Money(invoice.Due);
        payload["currency"] = "AFN";
        payload["method"] = method;
        payload["business_date"] = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        payload["reference"] = string.IsNullOrWhiteSpace(reference) ? null : reference.Trim();
        return Build(tenant, actor, revision, key, supplier ? "mobile.supplier.payment" : "mobile.customer.payment", payload, createdAt);
    }

    public static NativePurchaseCommand WriteOff(string tenant, string actor, string revision, Guid key, string location,
        ConnectedStockBatch batch, DateOnly businessDate, string reason, DateTimeOffset createdAt)
    {
        if (batch.Available <= 0 || batch.Status == "recalled" || string.IsNullOrWhiteSpace(reason) || reason.Trim().Length > 500 ||
            !DateOnly.TryParseExact(batch.ExpiresAt, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var expiry) ||
            expiry >= businessDate)
            throw new ArgumentException("Review expired batch and reason.");
        var payload = ConnectedBase(actor, revision, key, location);
        payload["batch_id"] = Required(batch.Id);
        payload["quantity"] = Money(batch.Available);
        payload["reason"] = reason.Trim();
        return Build(tenant, actor, revision, key, "mobile.inventory.write_off", payload, createdAt);
    }

    public static NativePurchaseCommand SaleReturn(string tenant, string actor, string revision, Guid key, DateOnly day,
        string location, string saleId, decimal expectedDue, decimal total,
        IReadOnlyList<(string LineId, decimal Quantity)> lines, IReadOnlyList<(string Method, decimal Amount)> refunds,
        string reason, DateTimeOffset createdAt)
    {
        if (total <= 0 || expectedDue < 0 || lines.Count is < 1 or > 100 || refunds.Count is < 1 or > 4 ||
            lines.Any(x => x.Quantity <= 0) || lines.Select(x => x.LineId).Distinct(StringComparer.Ordinal).Count() != lines.Count ||
            refunds.Any(x => x.Amount <= 0 || x.Method is not ("cash" or "bank" or "mobile" or "credit")) ||
            refunds.Select(x => x.Method).Distinct(StringComparer.Ordinal).Count() != refunds.Count ||
            refunds.Sum(x => x.Amount) != total || string.IsNullOrWhiteSpace(reason) || reason.Trim().Length > 1000)
            throw new ArgumentException("Review original sale lines and confirmed refund allocation.");
        var payload = ConnectedBase(actor, revision, key, location);
        payload["sale_id"] = Required(saleId);
        payload["business_date"] = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        payload["expected_due"] = Money(expectedDue);
        payload["expected_return_total"] = Money(total);
        payload["reason"] = reason.Trim();
        payload["lines"] = lines.Select(x => new { sale_line_id = Required(x.LineId), quantity = Money(x.Quantity) }).ToArray();
        payload["refunds"] = refunds.Select(x => new { method = x.Method, amount = Money(x.Amount) }).ToArray();
        return Build(tenant, actor, revision, key, "mobile.branch.sale.return", payload, createdAt);
    }

    public static NativePurchaseCommand TransferRequest(string tenant, string actor, string revision, Guid key,
        string source, string destination, IReadOnlyList<(string BatchId, decimal Quantity)> lines, string? notes, DateTimeOffset createdAt)
    {
        if (source == destination || lines.Count is < 1 or > 100 || lines.Any(x => x.Quantity <= 0) ||
            lines.Select(x => x.BatchId).Distinct(StringComparer.Ordinal).Count() != lines.Count || notes?.Length > 1000)
            throw new ArgumentException("Review source, destination and distinct transfer batches.");
        var payload = ConnectedBase(actor, revision, key, source);
        payload["destination_location_id"] = Required(destination);
        payload["notes"] = string.IsNullOrWhiteSpace(notes) ? null : notes.Trim();
        payload["lines"] = lines.Select(x => new { source_batch_id = Required(x.BatchId), quantity = Money(x.Quantity) }).ToArray();
        return Build(tenant, actor, revision, key, "connected.branch.transfer.request.v1", payload, createdAt);
    }

    public static NativePurchaseCommand TransferTransition(string tenant, string actor, string revision, Guid key,
        string endpoint, string transferId, string operation, IReadOnlyList<(string LineId, decimal Quantity)> lines, DateTimeOffset createdAt)
    {
        if (operation is not ("approve" or "cancel" or "dispatch" or "receive") ||
            (operation == "receive" ? lines.Count is < 1 or > 100 : lines.Count != 0) ||
            lines.Any(x => x.Quantity <= 0) || lines.Select(x => x.LineId).Distinct(StringComparer.Ordinal).Count() != lines.Count)
            throw new ArgumentException("Review transfer action and receipt quantities.");
        var payload = ConnectedBase(actor, revision, key, endpoint);
        payload["transfer_id"] = Required(transferId);
        payload["operation"] = operation;
        payload["lines"] = lines.Select(x => new { line_id = Required(x.LineId), quantity = Money(x.Quantity) }).ToArray();
        return Build(tenant, actor, revision, key, "connected.branch.transfer.transition.v1", payload, createdAt);
    }

    public static NativePurchaseCommand ExpensePost(string tenant, string actor, string revision, Guid key,
        DateOnly day, string location, string expenseAccount, string paymentAccount, decimal amount,
        string? payee, string? reference, string? notes, DateTimeOffset createdAt)
    {
        if (amount <= 0 || payee?.Length > 180 || reference?.Length > 160 || notes?.Length > 2000)
            throw new ArgumentException("Review expense details.");
        var payload = ConnectedBase(actor, revision, key, location);
        payload["business_date"] = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        payload["currency"] = "AFN";
        payload["expense_account_id"] = Required(expenseAccount);
        payload["payment_account_id"] = Required(paymentAccount);
        payload["amount"] = Money(amount);
        payload["payee"] = payee;
        payload["reference"] = reference;
        payload["notes"] = notes;
        return Build(tenant, actor, revision, key, "connected.expense.post.v1", payload, createdAt);
    }

    public static NativePurchaseCommand ExpenseReverse(string tenant, string actor, string revision, Guid key,
        DateOnly day, string location, string expenseId, decimal amount, string reason, DateTimeOffset createdAt)
    {
        if (amount <= 0 || string.IsNullOrWhiteSpace(reason) || reason.Length > 500)
            throw new ArgumentException("Review expense and reversal reason.");
        var payload = ConnectedBase(actor, revision, key, location);
        payload["business_date"] = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        payload["expense_id"] = Required(expenseId);
        payload["expected_amount"] = Money(amount);
        payload["reason"] = reason.Trim();
        return Build(tenant, actor, revision, key, "connected.expense.reverse.v1", payload, createdAt);
    }

    public static NativePurchaseCommand CashierShift(string tenant, string actor, string revision, Guid key,
        DateOnly day, string location, string operation, string? shiftId, decimal cash, string? notes, DateTimeOffset createdAt)
    {
        if (operation is not ("open" or "close" or "finalize") ||
            (operation == "close" ? string.IsNullOrWhiteSpace(shiftId) : shiftId is not null) || notes?.Length > 1000)
            throw new ArgumentException("Review cashier shift action.");
        var payload = ConnectedBase(actor, revision, key, location);
        payload["business_date"] = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        payload["operation"] = operation;
        payload["shift_id"] = shiftId is null ? null : Required(shiftId);
        payload["cash"] = Money(cash);
        payload["notes"] = notes;
        return Build(tenant, actor, revision, key, "mobile.cashier.shift", payload, createdAt);
    }

    public static NativePurchaseCommand ClosingTransition(string tenant, string actor, string revision, Guid key,
        DateOnly day, string location, string closingId, string expectedStatus, string operation, string? reason, DateTimeOffset createdAt)
    {
        if (operation is not ("approve" or "reopen") ||
            (operation == "approve" ? expectedStatus != "finalized" : expectedStatus is not ("finalized" or "approved")) ||
            (operation == "reopen" && string.IsNullOrWhiteSpace(reason)) || reason?.Length > 500)
            throw new ArgumentException("Review current daily closing state.");
        var payload = ConnectedBase(actor, revision, key, location);
        payload["business_date"] = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        payload["closing_id"] = Required(closingId);
        payload["expected_status"] = expectedStatus;
        payload["operation"] = operation;
        payload["reason"] = reason;
        return Build(tenant, actor, revision, key, "mobile.branch.closing.transition", payload, createdAt);
    }

    public static NativePurchaseCommand ProfileSettings(string tenant, string actor, string revision, Guid key,
        string location, ConnectedEditableProfile expected, ConnectedEditableProfile updated, DateTimeOffset createdAt)
    {
        static Dictionary<string, object?> Profile(ConnectedEditableProfile profile)
        {
            if (string.IsNullOrWhiteSpace(profile.Name) || profile.Name.Length > 160 ||
                profile.Phone?.Length > 40 || profile.Address?.Length > 500 || profile.ReceiptFooter?.Length > 500)
                throw new ArgumentException("Review pharmacy profile settings.");
            return new() { ["name"] = profile.Name.Trim(), ["phone"] = profile.Phone,
                ["address"] = profile.Address, ["receipt_footer"] = profile.ReceiptFooter };
        }
        var payload = ConnectedBase(actor, revision, key, location);
        payload["expected"] = Profile(expected);
        payload["profile"] = Profile(updated);
        return Build(tenant, actor, revision, key, "connected.settings.profile.v1", payload, createdAt);
    }

    private static Dictionary<string, object?> ConnectedBase(string actor, string revision, Guid key, string location)
    {
        if (key == Guid.Empty || !Regex.IsMatch(revision, "^[a-f0-9]{64}$")) throw new ArgumentException("Current scope required.");
        return new(StringComparer.Ordinal) {
            ["idempotency_key"] = key.ToString(), ["actor_id"] = Required(actor), ["scope_revision"] = revision,
            ["stock_location_id"] = Required(location)
        };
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
