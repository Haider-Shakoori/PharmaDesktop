using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using BusinessOS.Pharmacy.Application.Abstractions.Authentication;
using BusinessOS.Pharmacy.Application.Abstractions.Sync;
using BusinessOS.Pharmacy.Application.Abstractions.Time;
using BusinessOS.Pharmacy.Domain.Authentication;
using BusinessOS.Pharmacy.Licensing;

namespace BusinessOS.Pharmacy.Sync;

public sealed record NativeDesktopScope(string TenantId, string UserId, string Revision,
    string Mode, IReadOnlySet<string> Locations, IReadOnlySet<string> Permissions,
    bool CsvEnabled, bool ReturnEnabled, bool CorrectionEnabled, DateOnly? BusinessDate)
{
    public static NativeDesktopScope Parse(JsonElement data)
    {
        string Text(string name) => data.GetProperty(name).GetString()
            ?? throw new InvalidOperationException("Missing scope identity.");
        bool Enabled(string name) => data.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
        HashSet<string> Set(string name) => data.GetProperty(name).EnumerateArray()
            .Select(x => x.GetString() ?? throw new InvalidOperationException("Invalid scope item."))
            .ToHashSet(StringComparer.Ordinal);
        var revision = Text("revision");
        if (!Regex.IsMatch(revision, "^[a-f0-9]{64}$"))
            throw new InvalidOperationException("Invalid branch revision.");
        DateOnly? date = data.TryGetProperty("business_date", out var day) &&
            day.ValueKind == JsonValueKind.String &&
            DateOnly.TryParseExact(day.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
            ? parsed : null;
        return new(Text("tenant_id"), Text("user_id"), revision, Text("mode"), Set("location_ids"),
            Set("permissions"), Enabled("native_csv_import_v1"), Enabled("native_purchase_return_v1"),
            Enabled("native_purchase_correction_v1"), date);
    }

    public void DemandPurchase(UserSessionSnapshot user, string location, bool correction, bool refund)
    {
        if (TenantId != user.TenantId || UserId != user.UserId || BusinessDate is null ||
            !Locations.Contains(location) || (correction ? !CorrectionEnabled : !ReturnEnabled))
            throw new InvalidOperationException("The purchase operation is outside current server authority.");
        var required = new List<string> { "purchases.manage", "inventory.adjust", "accounting.manage" };
        if (refund) required.Add("purchases.pay");
        if (required.Any(x => !Permissions.Contains(x) || !user.HasPermission(x)))
            throw new InvalidOperationException("Current purchasing permission is required.");
    }

    public void DemandCsv(UserSessionSnapshot user, string kind, string? location)
    {
        NativeCsvCommand.ValidateScope(Revision, kind, location);
        if (!CsvEnabled || TenantId != user.TenantId || UserId != user.UserId)
            throw new InvalidOperationException("Cloud CSV import is not enabled for the current account.");
        var permissions = kind == "medicines" ? new[] { "medicines.manage" }
            : new[] { "inventory.manage", "inventory.adjust", "accounting.manage" };
        if (permissions.Any(x => !Permissions.Contains(x) || !user.HasPermission(x)) ||
            (kind == "medicines" ? Mode != "all" : !Locations.Contains(location!)))
            throw new InvalidOperationException("CSV import is outside the current authorized scope.");
    }
}

/// <summary>Online server-authoritative native operations. Never falls back to local writes.</summary>
public sealed class NativeDesktopWorkspace(CloudSyncClient client, INativePurchaseRequestStore requests,
    IUserSessionService sessions, IUserSessionStore protectedSessions, IClock clock)
{
    private readonly SemaphoreSlim gate = new(1, 1);

    private async Task<(UserSessionSnapshot User, string Token, NativeDesktopScope Scope)> AuthorityAsync(CancellationToken ct)
    {
        var user = sessions.Current;
        var state = await protectedSessions.LoadAsync(ct);
        if (user is null || !user.IsValidAt(clock.UtcNow) || state is null ||
            string.IsNullOrWhiteSpace(state.AccessToken) || state.User.UserId != user.UserId ||
            state.User.TenantId != user.TenantId || state.User.ActivationId != user.ActivationId ||
            !string.Equals(state.User.DeviceId, user.DeviceId, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Sign in online with the current pharmacy account.");
        var scope = await client.GetNativeScopeAsync(state.AccessToken, ct);
        DemandCurrentSession(user);
        if (scope.TenantId != user.TenantId || scope.UserId != user.UserId)
            throw new InvalidOperationException("Current scope identity changed.");
        return (user, state.AccessToken, scope);
    }

    private void DemandCurrentSession(UserSessionSnapshot user)
    {
        if (sessions.Current != user || !user.IsValidAt(clock.UtcNow))
            throw new InvalidOperationException("Current session changed or expired.");
    }

    public async Task<IReadOnlyList<NativePurchaseLocation>> ReadPurchasingLocationsAsync(CancellationToken ct = default)
    {
        var (user, token, scope) = await AuthorityAsync(ct);
        if (!scope.ReturnEnabled && !scope.CorrectionEnabled)
            throw new InvalidOperationException("Native purchasing is not enabled.");
        var locations = scope.Locations.Where(location =>
        {
            try { scope.DemandPurchase(user, location, correction: !scope.ReturnEnabled, refund: false); return true; }
            catch (InvalidOperationException) { return false; }
        }).ToHashSet(StringComparer.Ordinal);
        if (locations.Count == 0)
            throw new InvalidOperationException("No authorized purchasing locations.");
        var rows = await client.ReadNativePurchaseStreamAsync(token, scope, "stock_locations", ct);
        var (currentUser, _, currentScope) = await AuthorityAsync(ct);
        if (currentUser != user || currentScope.Revision != scope.Revision)
            throw new InvalidOperationException("Purchasing authority changed while reading.");
        return rows.Where(row => row.GetProperty("is_active").GetBoolean() &&
                locations.Contains(row.GetProperty("id").GetString()!))
            .Select(row => new NativePurchaseLocation(row.GetProperty("id").GetString()!,
                row.GetProperty("name").GetString()!, row.GetProperty("code").GetString()!))
            .OrderBy(row => row.Name, StringComparer.CurrentCulture).ToArray();
    }

    public async Task<NativePurchasingSnapshot> ReadPurchasingAsync(string location, CancellationToken ct = default)
    {
        var (user, token, scope) = await AuthorityAsync(ct);
        scope.DemandPurchase(user, location, correction: !scope.ReturnEnabled, refund: false);
        var orders = await client.ReadNativePurchaseStreamAsync(token, scope, "purchase_orders", ct);
        DemandCurrentSession(user);
        var invoices = await client.ReadNativePurchaseStreamAsync(token, scope, "purchase_invoices", ct);
        DemandCurrentSession(user);
        var receipts = await client.ReadNativePurchaseStreamAsync(token, scope, "goods_receipts", ct);
        DemandCurrentSession(user);
        var batches = scope.ReturnEnabled
            ? await client.ReadNativePurchaseStreamAsync(token, scope, "inventory", ct)
            : Array.Empty<JsonElement>();
        var medicines = scope.CorrectionEnabled
            ? await client.ReadNativePurchaseStreamAsync(token, scope, "medicines", ct)
            : Array.Empty<JsonElement>();
        var (currentUser, _, currentScope) = await AuthorityAsync(ct);
        if (currentUser != user || currentScope.Revision != scope.Revision ||
            currentScope.BusinessDate != scope.BusinessDate)
            throw new InvalidOperationException("Purchasing authority changed while reading. Refresh records.");
        return NativePurchasingSnapshot.Create(scope, location, orders, invoices, receipts, batches) with
        {
            Medicines = medicines.Where(x => x.GetProperty("is_active").GetBoolean())
                .Select(x => new NativeCorrectionMedicine(x.GetProperty("id").GetString()!,
                    x.GetProperty("brand_name").GetString()!,
                    x.TryGetProperty("strength", out var strength) && strength.ValueKind == JsonValueKind.String
                        ? strength.GetString() : null))
                .OrderBy(x => x.Label, StringComparer.CurrentCulture).ToArray(),
            BusinessDate = scope.BusinessDate
        };
    }

    public async Task<NativeReturnPreview> PreviewReturnAsync(NativeReturnInput input, CancellationToken ct = default)
    {
        var (user, token, scope) = await AuthorityAsync(ct);
        scope.DemandPurchase(user, input.Location, correction: false, refund: false);
        var preview = await client.GetReturnPreviewAsync(token, scope, input, ct);
        DemandCurrentSession(user);
        return preview;
    }

    public async Task<CloudSyncPushAcknowledgement> PostReturnAsync(NativeReturnPreview preview, decimal confirmedRefund,
        string method, string? reference, string reason, CancellationToken ct = default)
    {
        if (confirmedRefund != preview.Refund)
            throw new InvalidOperationException("Confirm the exact received refund or supplier credit.");
        return await SubmitPurchaseAsync(preview.Input.Location, false, confirmedRefund > 0m,
            (user, scope, key, createdAt) =>
            {
                if (preview.TenantId != user.TenantId || preview.UserId != user.UserId ||
                    preview.Revision != scope.Revision || preview.BusinessDate != scope.BusinessDate)
                    throw new InvalidOperationException("Return preview changed; calculate again.");
                var i = preview.Input;
                return NativePurchaseCommand.Return(user.TenantId, user.UserId, scope.Revision, key,
                    preview.BusinessDate, i.Order, i.Invoice, i.Supplier, i.ReceiptLine, i.Batch, i.Location,
                    i.Quantity, preview.Available, preview.Total, preview.Paid, preview.Due,
                    preview.Credit, preview.InventoryValue, confirmedRefund, i.RefundableLanded,
                    method, reference, reason, createdAt);
            }, ct);
    }

    public Task<CloudSyncPushAcknowledgement> CorrectPurchaseAsync(string order, string invoice, string supplier,
        string location, IReadOnlyList<string> receiptIds, decimal total, string reason, CancellationToken ct = default) =>
        SubmitPurchaseAsync(location, true, false, (user, scope, key, createdAt) =>
            NativePurchaseCommand.Correction(user.TenantId, user.UserId, scope.Revision, key,
                scope.BusinessDate!.Value, order, invoice, supplier, location, receiptIds, total, reason, createdAt), ct);

    private static void DemandCorrectionCompletion(UserSessionSnapshot user, NativeDesktopScope scope)
    {
        foreach (var permission in new[] { "purchases.approve", "inventory.manage" })
            if (!user.HasPermission(permission) || !scope.Permissions.Contains(permission))
                throw new InvalidOperationException("Purchase approval and inventory posting permissions are required.");
    }

    public Task<CloudSyncPushAcknowledgement> CompleteCorrectionAsync(NativeCorrectionDraft draft,
        IReadOnlyList<NativeCorrectionDraftLine> lines, DateOnly dueDate, string reviewedRevision,
        CancellationToken ct = default) =>
        SubmitPurchaseAsync(draft.Location, true, false, (user, scope, key, createdAt) =>
        {
            DemandCorrectionCompletion(user, scope);
            if (scope.Revision != reviewedRevision)
                throw new InvalidOperationException("Correction scope changed; refresh the draft.");
            return NativePurchaseCommand.CompleteCorrection(user.TenantId, user.UserId, scope.Revision,
                key, scope.BusinessDate!.Value, draft, lines, dueDate, createdAt);
        }, ct);

    private async Task<CloudSyncPushAcknowledgement> SubmitPurchaseAsync(string location, bool correction, bool refund,
        Func<UserSessionSnapshot, NativeDesktopScope, Guid, DateTimeOffset, NativePurchaseCommand> build, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            var (user, token, scope) = await AuthorityAsync(ct);
            scope.DemandPurchase(user, location, correction, refund);
            var pending = await requests.PendingAsync(ct);
            DemandCurrentSession(user);
            if (pending is not null && (pending.TenantId != user.TenantId || pending.ActorUserId != user.UserId))
                throw new InvalidOperationException("Retained request belongs to a different account.");
            var command = build(user, scope, pending is null ? Guid.NewGuid() : Guid.Parse(pending.IdempotencyKey),
                pending?.CreatedAt ?? clock.UtcNow);
            if (pending is not null && (pending.EventType != command.Event.EventType ||
                pending.PayloadJson != command.Event.PayloadJson))
                throw new InvalidOperationException("Resolve the original retained request first.");
            return await new NativePurchaseCommandJournal(requests, client).SubmitAsync(command, token, scope.Revision, ct);
        }
        finally { gate.Release(); }
    }

    public async Task<CloudSyncPushAcknowledgement?> RetryPurchaseAsync(CancellationToken ct = default)
    {
        await gate.WaitAsync(ct);
        try
        {
            var (user, token, scope) = await AuthorityAsync(ct);
            var pending = await requests.PendingAsync(ct);
            DemandCurrentSession(user);
            if (pending is not null && (pending.TenantId != user.TenantId || pending.ActorUserId != user.UserId))
                throw new InvalidOperationException("Retained request belongs to a different account.");
            if (pending is null) return null;
            var command = NativePurchaseCommand.Restore(pending);
            using var document = JsonDocument.Parse(pending.PayloadJson);
            var payload = document.RootElement;
            var completion = pending.EventType == "purchase.correction.complete.v1";
            var correction = pending.EventType == "purchase.correction.v1" || completion;
            scope.DemandPurchase(user, payload.GetProperty(completion ? "stock_location_id" : "location_id").GetString()!, correction,
                !correction && payload.GetProperty("confirmed_refund").GetString() != "0.0000");
            if (completion) DemandCorrectionCompletion(user, scope);
            if (scope.Revision != command.ScopeRevision ||
                payload.GetProperty("business_date").GetString() != scope.BusinessDate!.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
                throw new InvalidOperationException("Original purchase scope or business date changed; request retained.");
            return await new NativePurchaseCommandJournal(requests, client).SubmitAsync(command, token, scope.Revision, ct);
        }
        finally { gate.Release(); }
    }

    public async Task<string> CsvTemplateAsync(string kind, string? location, CancellationToken ct = default)
    {
        var (user, token, scope) = await AuthorityAsync(ct);
        scope.DemandCsv(user, kind, location);
        var template = await client.GetCsvTemplateAsync(token, scope.Revision, kind, location, ct);
        DemandCurrentSession(user);
        return template;
    }

    public async Task<NativeCsvImportReceipt> ImportCsvAsync(string kind, string? location, string csv, CancellationToken ct = default)
    {
        await gate.WaitAsync(ct);
        try
        {
            var (user, token, scope) = await AuthorityAsync(ct);
            scope.DemandCsv(user, kind, location);
            var pending = await requests.PendingAsync(ct);
            DemandCurrentSession(user);
            if (pending is not null && (pending.TenantId != user.TenantId || pending.ActorUserId != user.UserId))
                throw new InvalidOperationException("Retained request belongs to a different account.");
            NativeCsvCommand command;
            if (pending is not null)
            {
                command = NativeCsvCommand.Restore(pending);
                var proposed = NativeCsvCommand.Create(user.TenantId, user.UserId, scope.Revision,
                    Guid.Parse(pending.IdempotencyKey), kind, location, csv, pending.CreatedAt);
                if (proposed.Event.PayloadJson != pending.PayloadJson)
                    throw new InvalidOperationException("Resolve the original retained request before importing another file.");
            }
            else command = NativeCsvCommand.Create(user.TenantId, user.UserId, scope.Revision,
                Guid.NewGuid(), kind, location, csv, clock.UtcNow);
            return await new NativeCsvCommandJournal(requests, client).SubmitAsync(command, token, scope.Revision, ct);
        }
        finally { gate.Release(); }
    }

    public Task<NativeCsvImportReceipt?> RetryCsvAsync(CancellationToken ct = default) =>
        RetryCsvCoreAsync(null, null, ct);

    public Task<NativeCsvImportReceipt?> RetryCsvAsync(string expectedKind, string? expectedLocation,
        CancellationToken ct = default) =>
        RetryCsvCoreAsync(expectedKind, expectedLocation, ct);

    private async Task<NativeCsvImportReceipt?> RetryCsvCoreAsync(string? expectedKind, string? expectedLocation,
        CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            var (user, token, scope) = await AuthorityAsync(ct);
            var pending = await requests.PendingAsync(ct);
            DemandCurrentSession(user);
            if (pending is not null && (pending.TenantId != user.TenantId || pending.ActorUserId != user.UserId))
                throw new InvalidOperationException("Retained request belongs to a different account.");
            if (pending is null) return null;
            var command = NativeCsvCommand.Restore(pending);
            using var payload = JsonDocument.Parse(pending.PayloadJson);
            var kind = payload.RootElement.GetProperty("kind").GetString()!;
            var location = payload.RootElement.GetProperty("location_id").GetString();
            if (expectedKind is not null && (kind != expectedKind || location != expectedLocation))
                throw new InvalidOperationException("Original CSV belongs to a different workspace or location.");
            scope.DemandCsv(user, kind, location);
            return await new NativeCsvCommandJournal(requests, client).SubmitAsync(command, token, scope.Revision, ct);
        }
        finally { gate.Release(); }
    }
}
