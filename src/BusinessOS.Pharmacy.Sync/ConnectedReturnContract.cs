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

public sealed record ConnectedSaleReturnLine(string Id, string Description, decimal Sold, decimal Remaining, decimal Total)
{
    public string Label => $"{Description} · {Remaining:0.####}";
}
public sealed record ConnectedSaleReturnSource(DateOnly BusinessDate, string SaleId, string Number, decimal Due, IReadOnlyList<ConnectedSaleReturnLine> Lines);
public sealed record ConnectedSaleReturnQuote(DateOnly BusinessDate, string SaleId, decimal Due, decimal Total, decimal Credit, IReadOnlyList<(string Method, decimal Amount)> Refunds);
public sealed record ConnectedTransferDestination(string Id, string BranchId, string Name);
public sealed record ConnectedTransferLine(string Id, string Medicine, string Batch, decimal Quantity, decimal Received)
{
    public string Label => $"{Medicine} · {Batch} · {Quantity - Received:0.####}";
}
public sealed record ConnectedTransferItem(string Id, string Status, string Source, string Destination, IReadOnlyList<string> Actions, IReadOnlyList<ConnectedTransferLine> Lines)
{
    public string Label => $"{Id} · {Status}";
}
public sealed record ConnectedTransferSnapshot(DateOnly BusinessDate, bool CanRequest, bool HasMore, IReadOnlyList<ConnectedTransferDestination> Destinations, IReadOnlyList<ConnectedTransferItem> Items);

public sealed record ConnectedFinanceAccount(string Id, string Code, string Name)
{
    public string Label => $"{Code} · {Name}";
}
public sealed record ConnectedFinanceExpense(string Id, string Number, decimal Amount, string Status, string Payee)
{
    public string Label => $"{Number} · {Payee} · {Amount:0.####} AFN · {Status}";
}
public sealed record ConnectedFinanceShift(string Id, decimal OpeningCash);
public sealed record ConnectedFinanceClosing(string Id, string Status, decimal ExpectedCash, decimal CountedCash, decimal Variance);
public sealed record ConnectedFinanceSnapshot(DateOnly BusinessDate, bool ShiftsEnabled, bool CanPostExpense, bool CanReverseExpense,
    bool CanOpenShift, bool CanCloseShift, bool CanFinalize, bool CanApprove, bool CanReopen, ConnectedFinanceShift? Shift,
    ConnectedFinanceClosing? Closing, IReadOnlyDictionary<string, decimal> Summary, IReadOnlyList<ConnectedFinanceAccount> ExpenseAccounts,
    IReadOnlyList<ConnectedFinanceAccount> PaymentAccounts, IReadOnlyList<ConnectedFinanceExpense> Expenses, bool ExpensesHasMore);

public sealed record ConnectedHistoricalFinance(DateOnly From, DateOnly To, IReadOnlyDictionary<string, decimal> Metrics,
    int UnpostedSales, int NonAfnLines, int UnvaluedTransferLines);

public sealed record ConnectedDetailedReport(string Kind, DateOnly From, DateOnly To, IReadOnlyList<string> Columns,
    IReadOnlyList<IReadOnlyList<string>> Rows, string? NextCursor);

public sealed record ConnectedAdminUser(string Id, string Name, string Email, bool Active, string BranchAccess, IReadOnlyList<string> Roles, IReadOnlyList<string> Branches);
public sealed record ConnectedAdminRole(string Id, string Code, string Name, bool System, IReadOnlyList<string> Permissions);
public sealed record ConnectedEditableProfile(string Name, string? Phone, string? Address, string? ReceiptFooter);
public sealed record ConnectedAdministration(IReadOnlyList<ConnectedAdminUser> Users, IReadOnlyList<ConnectedAdminRole> Roles,
    IReadOnlyDictionary<string, string> Settings, bool UsersHasMore, bool RolesHasMore, bool CanReviewUsers, bool CanReviewRoles, bool CanReviewSettings, bool CanEditProfile, ConnectedEditableProfile? Profile);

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
    internal static ConnectedSaleReturnSource SaleReturnSource(JsonElement e, BranchSyncScope scope, string location, string number)
    {
        var day = Identity(e, scope, location);
        if (Text(e, "sale_number") != number) throw Denied();
        var rows = e.GetProperty("lines");
        if (rows.GetArrayLength() is < 1 or > 100) throw Denied();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var lines = new List<ConnectedSaleReturnLine>();
        foreach (var row in rows.EnumerateArray())
        {
            Unique(row);
            var id = Text(row, "id");
            var sold = Money(row, "sold");
            var remaining = Money(row, "remaining");
            if (!seen.Add(id) || sold <= 0 || remaining > sold) throw Denied();
            lines.Add(new(id, Text(row, "description", true), sold, remaining, Money(row, "line_total")));
        }
        return new(day, Text(e, "sale_id"), number, Money(e, "due"), lines);
    }

    internal static ConnectedSaleReturnQuote SaleReturnQuote(JsonElement e, BranchSyncScope scope, string location, ConnectedSaleReturnSource source)
    {
        var day = Identity(e, scope, location);
        var due = Money(e, "due");
        var total = Money(e, "total");
        var credit = Money(e, "credit");
        if (day != source.BusinessDate || Text(e, "sale_id") != source.SaleId || due != source.Due ||
            total <= 0 || credit != Math.Min(total, due)) throw Denied();
        var rows = e.GetProperty("refunds");
        if (rows.GetArrayLength() is < 1 or > 4) throw Denied();
        var refunds = new List<(string Method, decimal Amount)>();
        foreach (var row in rows.EnumerateArray())
        {
            Unique(row);
            var method = Text(row, "method");
            var amount = Money(row, "amount");
            if (method is not ("cash" or "bank" or "mobile" or "credit") || amount <= 0 || refunds.Any(x => x.Method == method)) throw Denied();
            refunds.Add((method, amount));
        }
        if (refunds.Sum(x => x.Amount) != total || refunds.Where(x => x.Method == "credit").Sum(x => x.Amount) != credit) throw Denied();
        return new(day, source.SaleId, due, total, credit, refunds);
    }

    internal static ConnectedTransferSnapshot Transfers(JsonElement e, BranchSyncScope scope, string location)
    {
        var day = Identity(e, scope, location);
        var canRequest = e.GetProperty("can_request").GetBoolean();
        var destinations = new List<ConnectedTransferDestination>();
        var destinationRows = e.GetProperty("destinations");
        if (destinationRows.GetArrayLength() > 1000 || (!canRequest && destinationRows.GetArrayLength() != 0)) throw Denied();
        foreach (var row in destinationRows.EnumerateArray())
        {
            Unique(row);
            var id = Text(row, "id");
            var branch = Text(row, "branch_id");
            if (id == location || branch == scope.BranchId || destinations.Any(x => x.Id == id)) throw Denied();
            destinations.Add(new(id, branch, Text(row, "name")));
        }
        var rows = e.GetProperty("items");
        if (rows.GetArrayLength() > 50) throw Denied();
        var items = new List<ConnectedTransferItem>();
        foreach (var row in rows.EnumerateArray())
        {
            Unique(row);
            var id = Text(row, "id");
            var source = Text(row, "source_location_id");
            var destination = Text(row, "destination_location_id");
            var status = Text(row, "status");
            if (source == destination || (source != location && destination != location) || items.Any(x => x.Id == id) ||
                status is not ("requested" or "approved" or "cancelled" or "in_transit" or "partially_received" or "received")) throw Denied();
            var actions = row.GetProperty("actions").EnumerateArray().Select(x => x.GetString() ?? throw Denied()).ToArray();
            if (actions.Length > 4 || actions.Distinct(StringComparer.Ordinal).Count() != actions.Length || actions.Any(x => x switch
            {
                "approve" => source != location || status != "requested",
                "cancel" => source != location || status is not ("requested" or "approved"),
                "dispatch" => source != location || status != "approved",
                "receive" => destination != location || status is not ("in_transit" or "partially_received"),
                _ => true
            })) throw Denied();
            var lines = new List<ConnectedTransferLine>();
            var lineRows = row.GetProperty("lines");
            if (lineRows.GetArrayLength() is < 1 or > 100) throw Denied();
            foreach (var line in lineRows.EnumerateArray())
            {
                Unique(line);
                var lineId = Text(line, "id");
                var quantity = Money(line, "quantity");
                var received = Money(line, "received");
                if (quantity <= 0 || received > quantity || lines.Any(x => x.Id == lineId)) throw Denied();
                lines.Add(new(lineId, Text(line, "medicine", true), Text(line, "batch_number", true), quantity, received));
            }
            items.Add(new(id, status, source, destination, actions, lines));
        }
        return new(day, canRequest, e.GetProperty("has_more").GetBoolean(), destinations, items);
    }

    internal static ConnectedAdministration Administration(JsonElement e, BranchSyncScope scope, string location)
    {
        _ = Identity(e, scope, location);
        if (Text(e, "management_channel") != "web") throw Denied();
        bool Flag(string key) => e.GetProperty(key).GetBoolean();
        var canUsers = Flag("can_review_users");
        var canRoles = Flag("can_review_roles");
        var canSettings = Flag("can_review_settings");
        var canEdit = Flag("can_edit_profile");
        if (canEdit && !canSettings) throw Denied();
        ConnectedEditableProfile? profile = null;
        var users = new List<ConnectedAdminUser>();
        var roles = new List<ConnectedAdminRole>();
        var settings = new Dictionary<string, string>(StringComparer.Ordinal);
        IReadOnlyList<string> Codes(JsonElement row, string field)
        {
            var result = row.GetProperty(field).EnumerateArray().Select(x => x.GetString() ?? throw Denied()).ToArray();
            if (result.Length > 1000 || result.Any(x => x.Length is < 1 or > 200 || x.Any(char.IsControl)) ||
                result.Distinct(StringComparer.Ordinal).Count() != result.Length) throw Denied();
            return result;
        }
        var directory = e.GetProperty("users");
        var roleRows = e.GetProperty("roles");
        if (directory.GetArrayLength() > 100 || roleRows.GetArrayLength() > 100 ||
            (!canUsers && directory.GetArrayLength() != 0) || (!canRoles && roleRows.GetArrayLength() != 0)) throw Denied();
        foreach (var row in directory.EnumerateArray())
        {
            Unique(row);
            var id = Text(row, "id");
            var mode = Text(row, "branch_access_mode");
            if (users.Any(x => x.Id == id) || mode is not ("all" or "assigned" or "none")) throw Denied();
            var branchRows = row.GetProperty("branches");
            if (branchRows.GetArrayLength() > 1000) throw Denied();
            var branches = branchRows.EnumerateArray().Select(b => { Unique(b); return Text(b, "name") + " · " + Text(b, "code"); }).ToArray();
            users.Add(new(id, Text(row, "name"), Text(row, "email"), row.GetProperty("active").GetBoolean(), mode, Codes(row, "roles"), branches));
        }
        foreach (var row in roleRows.EnumerateArray())
        {
            Unique(row);
            var id = Text(row, "id");
            if (roles.Any(x => x.Id == id)) throw Denied();
            roles.Add(new(id, Text(row, "code"), Text(row, "name"), row.GetProperty("system").GetBoolean(), Codes(row, "permissions")));
        }
        var policies = e.GetProperty("settings");
        if (canSettings)
        {
            Unique(policies);
            var profileRow = policies.GetProperty("profile");
            Unique(profileRow);
            string? Optional(string key) => profileRow.GetProperty(key).ValueKind == JsonValueKind.Null ? null : Text(profileRow, key, true);
            profile = new(Text(profileRow, "name"), Optional("phone"), Optional("address"), Optional("receipt_footer"));
            var groups = new Dictionary<string, string[]>(StringComparer.Ordinal)
            {
                ["profile"] = ["name", "phone", "address", "receipt_footer", "timezone", "locale", "currency"],
                ["daily_closing"] = ["cashier_shifts_enabled", "business_day_rollover_time", "opening_cash_mode", "require_counted_cash",
                    "variance_note_threshold", "allow_reopen", "require_close_before_next_day", "block_online_sales_after_close", "warn_unsynced_devices_before_close"],
                ["inventory"] = ["low_stock_threshold", "near_expiry_days", "block_expired_sales", "fefo_enabled"],
                ["sales"] = ["allow_credit_sales", "show_available_medicines", "allow_walk_in_total_override"]
            };
            foreach (var group in groups)
            {
                var row = policies.GetProperty(group.Key);
                Unique(row);
                foreach (var field in group.Value)
                {
                    var value = row.GetProperty(field);
                    if (value.ValueKind is not (JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null)) throw Denied();
                    var display = value.ToString();
                    if (display.Length > 4000 || display.Contains('\0')) throw Denied();
                    settings.Add(group.Key + "." + field, display);
                }
            }
        }
        else if (policies.ValueKind != JsonValueKind.Null) throw Denied();
        if (!canUsers && Flag("users_has_more") || !canRoles && Flag("roles_has_more")) throw Denied();
        return new(users, roles, settings, Flag("users_has_more"), Flag("roles_has_more"), canUsers, canRoles, canSettings, canEdit, profile);
    }

    internal static ConnectedDetailedReport DetailedReport(JsonElement e, BranchSyncScope scope, string location,
        string kind, DateOnly from, DateOnly to, string? after)
    {
        var day = Identity(e, scope, location);
        if (from > to || to > day || to.DayNumber - from.DayNumber > 366 ||
            Text(e, "kind") != kind || Text(e, "currency") != "AFN" ||
            Text(e, "from") != from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ||
            Text(e, "to") != to.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)) throw Denied();
        string[] expected = kind switch
        {
            "sales" => ["number", "date", "total", "discount", "paid", "current_due", "payment_status"],
            "returns" => ["number", "date", "refund_total", "reason"],
            "purchases" => ["number", "date", "supplier", "total", "paid", "current_due", "status"],
            "movements" => ["occurred_at", "medicine", "batch", "type", "quantity", "balance_after"],
            _ => throw Denied()
        };
        var columns = e.GetProperty("columns").EnumerateArray().Select(x => x.GetString()).ToArray();
        if (!columns.SequenceEqual(expected)) throw Denied();
        var records = e.GetProperty("rows");
        if (records.GetArrayLength() > 50) throw Denied();
        var rows = new List<IReadOnlyList<string>>();
        var previous = after;
        foreach (var row in records.EnumerateArray())
        {
            Unique(row);
            var id = Text(row, "id");
            if (id.Length != 26 || (previous is not null && string.CompareOrdinal(id, previous) <= 0)) throw Denied();
            previous = id;
            var values = row.GetProperty("values").EnumerateArray().Select(x => x.GetString() ?? throw Denied()).ToArray();
            if (values.Length != expected.Length || values.Any(x => x.Length > 4000 || x.Contains('\0'))) throw Denied();
            rows.Add(values);
        }
        var cursor = e.GetProperty("next_cursor").GetString();
        if (cursor is not null && (rows.Count != 50 || cursor != previous)) throw Denied();
        return new(kind, from, to, expected, rows, cursor);
    }

    internal static ConnectedHistoricalFinance HistoricalFinance(JsonElement e, BranchSyncScope scope, string location, DateOnly from, DateOnly to)
    {
        var day = Identity(e, scope, location);
        if (from > to || to > day || to.DayNumber - from.DayNumber > 366 ||
            Text(e, "from") != from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ||
            Text(e, "to") != to.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) || Text(e, "currency") != "AFN" ||
            Text(e, "stock_and_receivables_basis") != "current_snapshot" || Text(e, "cash_balance_basis") != "through_period_end")
            throw Denied();
        var row = e.GetProperty("metrics");
        Unique(row);
        var metrics = new Dictionary<string, decimal>(StringComparer.Ordinal);
        foreach (var field in new[] { "revenue", "cogs", "gross_profit", "expenses", "net_income", "cash_balance",
            "physical_stock_value", "in_transit_value", "total_stock_value", "sale_receivables" })
        {
            if (!decimal.TryParse(Text(row, field), NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign,
                CultureInfo.InvariantCulture, out var value) || Math.Abs(value) > 999999999999m || decimal.Round(value, 4) != value) throw Denied();
            metrics.Add(field, value);
        }
        int Count(string field)
        {
            var count = e.GetProperty(field).GetInt32();
            if (count < 0) throw Denied();
            return count;
        }
        if (metrics["gross_profit"] != metrics["revenue"] - metrics["cogs"] ||
            metrics["net_income"] != metrics["gross_profit"] - metrics["expenses"] ||
            metrics["total_stock_value"] != metrics["physical_stock_value"] + metrics["in_transit_value"]) throw Denied();
        return new(from, to, metrics, Count("unposted_sales"), Count("non_afn_lines"), Count("unvalued_transfer_lines"));
    }

    internal static ConnectedFinanceSnapshot Finance(JsonElement e, BranchSyncScope scope, string location)
    {
        var day = Identity(e, scope, location);
        bool Flag(string field) => e.GetProperty(field).GetBoolean();
        decimal Signed(JsonElement row, string field)
        {
            if (!decimal.TryParse(Text(row, field), NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign,
                CultureInfo.InvariantCulture, out var value) || Math.Abs(value) > 999999999999m || decimal.Round(value, 4) != value)
                throw Denied();
            return value;
        }
        IReadOnlyList<ConnectedFinanceAccount> Accounts(string field)
        {
            var rows = e.GetProperty(field);
            if (rows.GetArrayLength() > 100) throw Denied();
            var result = new List<ConnectedFinanceAccount>();
            foreach (var row in rows.EnumerateArray())
            {
                Unique(row);
                var id = Text(row, "id");
                if (result.Any(x => x.Id == id)) throw Denied();
                result.Add(new(id, Text(row, "code"), Text(row, "name")));
            }
            return result;
        }
        ConnectedFinanceShift? shift = null;
        var shiftRow = e.GetProperty("shift");
        if (shiftRow.ValueKind != JsonValueKind.Null)
        {
            Unique(shiftRow);
            if (Text(shiftRow, "status") != "open") throw Denied();
            shift = new(Text(shiftRow, "id"), Money(shiftRow, "opening_cash"));
        }
        ConnectedFinanceClosing? closing = null;
        var closingRow = e.GetProperty("closing");
        if (closingRow.ValueKind != JsonValueKind.Null)
        {
            Unique(closingRow);
            var status = Text(closingRow, "status");
            if (status is not ("finalized" or "approved" or "reopened")) throw Denied();
            closing = new(Text(closingRow, "id"), status, Signed(closingRow, "expected_cash"),
                Money(closingRow, "counted_cash"), Signed(closingRow, "variance"));
            if (closing.CountedCash - closing.ExpectedCash != closing.Variance) throw Denied();
        }
        var summary = new Dictionary<string, decimal>(StringComparer.Ordinal);
        var summaryRow = e.GetProperty("summary");
        if (summaryRow.ValueKind != JsonValueKind.Null)
        {
            Unique(summaryRow);
            if (Text(summaryRow, "business_date") != day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)) throw Denied();
            foreach (var field in new[] { "gross_sales", "discount_total", "returns_total", "cash_collected", "bank_collected",
                "mobile_collected", "credit_sales", "opening_cash", "expected_cash" })
                summary.Add(field, Signed(summaryRow, field));
        }
        var expenseRows = e.GetProperty("expenses");
        if (expenseRows.GetArrayLength() > 50) throw Denied();
        var expenses = new List<ConnectedFinanceExpense>();
        foreach (var row in expenseRows.EnumerateArray())
        {
            Unique(row);
            var id = Text(row, "id");
            var status = Text(row, "status");
            var amount = Money(row, "amount");
            if (expenses.Any(x => x.Id == id) || amount <= 0 || status is not ("posted" or "reversed")) throw Denied();
            expenses.Add(new(id, Text(row, "expense_number"), amount, status, Text(row, "payee", true)));
        }
        var enabled = Flag("cashier_shifts_enabled");
        var canOpen = Flag("can_open_shift");
        var canClose = Flag("can_close_shift");
        var canFinalize = Flag("can_finalize");
        var canApprove = Flag("can_approve");
        var canReopen = Flag("can_reopen");
        if ((canOpen && (!enabled || shift is not null)) || (canClose && shift is null) ||
            (canFinalize && (!enabled || shift is not null)) || (canApprove && closing?.Status != "finalized") ||
            (canReopen && closing?.Status is not ("finalized" or "approved"))) throw Denied();
        return new(day, enabled, Flag("can_post_expense"), Flag("can_reverse_expense"), canOpen, canClose,
            canFinalize, canApprove, canReopen, shift, closing, summary, Accounts("expense_accounts"),
            Accounts("payment_accounts"), expenses, Flag("expenses_has_more"));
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
