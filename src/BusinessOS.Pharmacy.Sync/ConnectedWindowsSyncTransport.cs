using System.Globalization;
using System.Text.Json;
using BusinessOS.Pharmacy.Application.Abstractions.Sync;
using BusinessOS.Pharmacy.Licensing;

namespace BusinessOS.Pharmacy.Sync;

/// <summary>
/// Opt-in online transport for a proof-verified v2 connected session.
/// Never feeds a legacy login/store, grants offline rights, or retries against v1.
/// Server authority is rechecked on every call.
/// </summary>
public sealed class ConnectedWindowsSyncTransport : IBranchCloudSyncTransport, IDisposable
{
    private readonly ConnectedWindowsSession _session;
    private readonly CloudSyncClient _client;
    private readonly HttpClient? _ownedPreviewHttp;
    private readonly StandaloneActivationClient? _proofVerifier;
    private readonly IStandaloneDeviceKey? _deviceKey;

    public ConnectedWindowsSyncTransport(ConnectedWindowsSession session, HttpMessageHandler? handler = null)
    {
        _session = RequireSession(session);
        DemandSession(session.AccessToken);
        _client = new CloudSyncClient(Options(), handler);
    }

    // The caller owns the already-enrolled key for the session lifetime.
    public ConnectedWindowsSyncTransport(ConnectedWindowsSession session, StandaloneActivationClient proofVerifier,
        IStandaloneDeviceKey deviceKey, HttpMessageHandler? handler = null) : this(session, handler)
    {
        _proofVerifier = proofVerifier ?? throw new ArgumentNullException(nameof(proofVerifier));
        _deviceKey = deviceKey ?? throw new ArgumentNullException(nameof(deviceKey));
    }

    private ConnectedWindowsSyncTransport(ConnectedWindowsSession session, HttpClient pinnedPreviewHttp, StandaloneActivationClient? verifier, IStandaloneDeviceKey? deviceKey)
    {
        _session = RequireSession(session);
        DemandSession(session.AccessToken);
        _ownedPreviewHttp = pinnedPreviewHttp;
        _proofVerifier = verifier;
        _deviceKey = deviceKey;
        _client = new CloudSyncClient(pinnedPreviewHttp, Options());
    }

    // Only the existing certificate-pinned HTTPS loopback factory may supply
    // this alternate origin. No production configuration can redirect tokens.
    public static ConnectedWindowsSyncTransport CreateLoopbackPreview(ConnectedWindowsSession session,
        int port, string certificateSha256, string signingPublicKey, IStandaloneDeviceKey? deviceKey = null)
    {
        var (verifier, http) = StandaloneActivationClient.CreateLoopbackPreview(port, certificateSha256, signingPublicKey);
        try
        {
            http.BaseAddress = new Uri(FormattableString.Invariant($"https://127.0.0.1:{port}"));
            return new ConnectedWindowsSyncTransport(session, http, deviceKey is null ? null : verifier, deviceKey);
        }
        catch
        {
            http.Dispose();
            throw;
        }
    }

    private static ConnectedWindowsSession RequireSession(ConnectedWindowsSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (string.IsNullOrWhiteSpace(session.ActivationId) || string.IsNullOrWhiteSpace(session.TenantId) ||
            string.IsNullOrWhiteSpace(session.AccessToken) || session.UserId <= 0)
            throw Denied();
        return session;
    }

    private static CloudSyncOptions Options() => new("https://darmaltoon.com",
        PushPath: "/api/v2/desktop/sync/push", PullPath: "/api/v2/desktop/sync/pull",
        StatusPath: "/api/v2/desktop/sync/status");

    public async Task<IReadOnlyList<ConnectedBranchChoice>> ListBranchesAsync(CancellationToken ct = default)
    {
        DemandSession(_session.AccessToken);
        var data = await _client.ReadConnectedScopeAsync(_session.AccessToken, ct);
        DemandSession(_session.AccessToken);
        try
        {
            var ids = data.GetProperty("branch_ids");
            if (ids.ValueKind != JsonValueKind.Array || ids.GetArrayLength() == 0)
                throw Denied();
            // ParseScope validates the entire identity, permissions, and
            // branch/location catalog, not only the chosen first branch.
            var first = ids[0].GetString() ?? throw Denied();
            _ = ParseScope(data, _session, first);
            return data.GetProperty("branches").EnumerateArray().Select(row =>
            {
                var id = row.GetProperty("id").GetString()!;
                var name = row.TryGetProperty("name", out var label) && label.ValueKind == JsonValueKind.String
                    ? label.GetString() : null;
                return new ConnectedBranchChoice(id, name is { Length: > 0 and <= 128 } && !name.Any(char.IsControl) ? name : id);
            }).ToArray();
        }
        catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException or ArgumentException or JsonException or FormatException)
        {
            throw Denied();
        }
    }

    public Task<CloudSyncPlatformPolicy> GetPolicyAsync(CancellationToken ct = default)
    {
        DemandSession(_session.AccessToken);
        return _client.GetPolicyAsync(_session.AccessToken, ct);
    }

    /// <summary>Explicit online selection; auto-select only if there is exactly one assigned branch.</summary>
    public async Task<BranchSyncScope> SelectScopeAsync(string? branchId = null, CancellationToken ct = default)
    {
        DemandSession(_session.AccessToken);
        var data = await _client.ReadConnectedScopeAsync(_session.AccessToken, ct);
        DemandSession(_session.AccessToken);
        return ParseScope(data, _session, branchId);
    }

    internal static BranchSyncScope ParseScope(JsonElement data, ConnectedWindowsSession session, string? branchId)
    {
        string Need(JsonElement value, string field)
        {
            if (value.ValueKind != JsonValueKind.Object)
                throw Denied();
            var fields = value.EnumerateObject().Where(x => x.NameEquals(field)).Take(2).ToArray();
            if (fields.Length != 1 || fields[0].Value.ValueKind != JsonValueKind.String ||
                fields[0].Value.GetString() is not { Length: > 0 and <= 128 } text || text.Any(char.IsControl))
                throw Denied();
            return text;
        }

        HashSet<string> Ids(string field)
        {
            var items = data.GetProperty(field);
            if (items.ValueKind != JsonValueKind.Array || items.GetArrayLength() > 10000)
                throw Denied();
            var result = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in items.EnumerateArray())
                if (item.ValueKind != JsonValueKind.String || item.GetString() is not { Length: > 0 and <= 128 } id ||
                    id.Any(char.IsControl) || !result.Add(id))
                    throw Denied();
            return result;
        }

        try
        {
            var user = session.UserId.ToString(CultureInfo.InvariantCulture);
            if (Need(data, "tenant_id") != session.TenantId || Need(data, "user_id") != user ||
                data.GetProperty("schema_version").GetInt32() != 1 ||
                data.GetProperty("offline_authorized").ValueKind != JsonValueKind.False ||
                Need(data, "enforcement") != "preview_only" || Need(data, "mode") is not ("all" or "assigned"))
                throw Denied();
            var revision = BranchSyncScope.RequireRevision(Need(data, "revision"));
            var branches = Ids("branch_ids");
            var locations = Ids("location_ids");
            var permissions = Ids("permissions");
            if (branchId is null)
                branchId = branches.Count == 1 ? branches.Single() : throw Denied();
            if (!branches.Contains(branchId))
                throw Denied();

            var branchRows = data.GetProperty("branches");
            if (branchRows.ValueKind != JsonValueKind.Array || branchRows.GetArrayLength() != branches.Count ||
                !branches.SetEquals(branchRows.EnumerateArray().Select(row => Need(row, "id"))) ||
                branchRows.EnumerateArray().Select(row => Need(row, "id")).Distinct(StringComparer.Ordinal).Count() != branches.Count)
                throw Denied();
            var locationRows = data.GetProperty("locations");
            if (locationRows.ValueKind != JsonValueKind.Array || locationRows.GetArrayLength() != locations.Count)
                throw Denied();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var selected = new List<string>();
            foreach (var row in locationRows.EnumerateArray())
            {
                var id = Need(row, "id");
                var parent = Need(row, "branch_id");
                if (!locations.Contains(id) || !branches.Contains(parent) || !seen.Add(id))
                    throw Denied();
                if (parent == branchId)
                    selected.Add(id);
            }
            return new BranchSyncScope(session.TenantId, user, session.ActivationId, branchId, revision,
                selected, permissions.Contains("pos.sell"), Guid.NewGuid());
        }
        catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException or ArgumentException or JsonException or FormatException)
        {
            throw Denied();
        }
    }

    public Task<CloudSyncPullPage> PullBranchAsync(string accessToken, string revision, string stream,
        string? cursor, int limit, CancellationToken cancellationToken = default)
    {
        DemandSession(accessToken);
        return _client.PullBranchAsync(accessToken, BranchSyncScope.RequireRevision(revision), stream, cursor, limit, cancellationToken);
    }

    public async Task<IReadOnlyList<CloudSyncPushAcknowledgement>> PushBranchAsync(string accessToken, string revision,
        IReadOnlyList<CloudSyncOutboxItem> events, CancellationToken cancellationToken = default)
    {
        DemandSession(accessToken);
        BranchSyncScope.RequireRevision(revision);
        if (events.Count == 0) return [];
        if (_proofVerifier is null || _deviceKey is null ||
            events.Any(e => e.TenantId != _session.TenantId ||
                e.ActorUserId != _session.UserId.ToString(CultureInfo.InvariantCulture) || e.EventType != "sale.completed"))
            throw Denied();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in events)
        {
            using var payload = JsonDocument.Parse(item.PayloadJson);
            if (payload.RootElement.ValueKind != JsonValueKind.Object ||
                payload.RootElement.TryGetProperty("walk_in_adjustment_v1", out _) ||
                string.IsNullOrWhiteSpace(item.IdempotencyKey) || !keys.Add(item.IdempotencyKey))
                throw Denied();
        }
        var results = new List<CloudSyncPushAcknowledgement>();
        foreach (var item in events)
        {
            cancellationToken.ThrowIfCancellationRequested();
            DemandSession(accessToken);
            var reply = await _client.PushProvenBranchAsync(accessToken, revision, item, (digest, data) =>
            {
                DemandSession(accessToken);
                return _proofVerifier.SignConnectedPushChallenge(_session, _deviceKey, revision, digest, data);
            }, cancellationToken);
            DemandSession(accessToken);
            if (reply.Count != 1 || reply[0].IdempotencyKey != item.IdempotencyKey ||
                (reply[0].Status == "accepted" && string.IsNullOrWhiteSpace(reply[0].ServerId)))
                throw new CloudSyncTransportException("Unknown connected sale outcome. Retain the original transaction.", true);
            results.Add(reply[0]);
        }
        return results;
    }

    // Explicit extended methods are separate from the generic sales outbox.
    public Task<CloudSyncPushAcknowledgement> PushPurchaseAsync(BranchSyncScope scope, NativePurchaseCommand command, CancellationToken ct = default)
    {
        if (command.ScopeRevision != scope.Revision)
            throw Denied();
        return PushExtendedAsync(scope, command.Event, false, ct);
    }

    public Task<CloudSyncPushAcknowledgement> PushAdjustmentAsync(BranchSyncScope scope, CloudSyncOutboxItem original, CancellationToken ct = default) =>
        PushExtendedAsync(scope, original, true, ct);

    private async Task<CloudSyncPushAcknowledgement> PushExtendedAsync(BranchSyncScope scope, CloudSyncOutboxItem item, bool adjustment, CancellationToken ct)
    {
        DemandSession(_session.AccessToken);
        if (_proofVerifier is null || _deviceKey is null || scope.TenantId != _session.TenantId ||
            scope.UserId != _session.UserId.ToString(CultureInfo.InvariantCulture) || scope.ActivationId != _session.ActivationId ||
            scope.AccessStamp == Guid.Empty || item.TenantId != scope.TenantId || item.ActorUserId != scope.UserId)
            throw Denied();
        using var payload = JsonDocument.Parse(item.PayloadJson);
        var p = payload.RootElement;
        string Get(string field) => p.GetProperty(field).GetString() ?? throw Denied();
        if (p.ValueKind != JsonValueKind.Object || p.EnumerateObject().Select(x => x.Name).Distinct(StringComparer.Ordinal).Count() != p.EnumerateObject().Count() ||
            Get("idempotency_key") != item.IdempotencyKey)
            throw Denied();
        if (adjustment)
        {
            var online = Get("protocol") == "connected_online_adjustment_v1";
            if (item.EventType != "inventory.adjusted" || (!online && Get("protocol") != "branch_inventory_adjustment_v1") ||
                (online && (Get("scope_revision") != scope.Revision || p.TryGetProperty("database_instance_id", out _))) ||
                Get("tenant_id") != scope.TenantId || Get("actor_user_id") != scope.UserId ||
                Get("branch_id") != scope.BranchId || !scope.IncludesLocation(Get("stock_location_id")) ||
                Get("local_id") != item.Id || !Guid.TryParseExact(Get("local_id"), "D", out var local) || local == Guid.Empty ||
                item.IdempotencyKey != $"{(online ? "connected-adjustment" : "inventory-adjustment")}:{Get("local_id")}:posted" ||
                !Guid.TryParseExact(Get(online ? "journal_instance_id" : "database_instance_id"), "D", out var db) || db == Guid.Empty)
                throw Denied();
        }
        else if (item.EventType is not ("purchase.return.v1" or "purchase.correction.v1" or "purchase.correction.complete.v1" or "connected.purchase.receive.v1" or "mobile.customer.payment" or "mobile.supplier.payment" or "mobile.inventory.write_off" or "mobile.branch.sale.return" or "connected.branch.transfer.request.v1" or "connected.branch.transfer.transition.v1" or "mobile.cashier.shift" or "mobile.branch.closing.transition" or "connected.expense.post.v1" or "connected.expense.reverse.v1" or "connected.settings.profile.v1") ||
            Get("actor_id") != scope.UserId || Get("scope_revision") != scope.Revision ||
            !scope.IncludesLocation(Get(item.EventType is "purchase.correction.complete.v1" or "connected.purchase.receive.v1" or "mobile.customer.payment" or "mobile.supplier.payment" or "mobile.inventory.write_off" or "mobile.branch.sale.return" or "connected.branch.transfer.request.v1" or "connected.branch.transfer.transition.v1" or "mobile.cashier.shift" or "mobile.branch.closing.transition" or "connected.expense.post.v1" or "connected.expense.reverse.v1" or "connected.settings.profile.v1" ? "stock_location_id" : "location_id")))
            throw Denied();

        var fresh = await SelectScopeAsync(scope.BranchId, ct);
        if (fresh.ScopeKey != scope.ScopeKey)
            throw Denied();
        var reply = await _client.PushProvenBranchAsync(_session.AccessToken, scope.Revision, item, (digest, data) =>
        {
            DemandSession(_session.AccessToken);
            return _proofVerifier.SignConnectedPushChallenge(_session, _deviceKey, scope.Revision, digest, data);
        }, ct);
        DemandSession(_session.AccessToken);
        if (reply.Count != 1 || reply[0].IdempotencyKey != item.IdempotencyKey ||
            (reply[0].Status == "accepted" && (string.IsNullOrWhiteSpace(reply[0].ServerId) || reply[0].RequiresReconciliation)))
            throw new CloudSyncTransportException("Unknown connected operation outcome. Retain the original transaction.", true);
        if (adjustment && reply[0].Status == "accepted")
        {
            var receipt = reply[0].BranchAdjustmentReceipt ?? throw Denied();
            _proofVerifier.VerifyConnectedAdjustmentReceipt(_session, _deviceKey, scope.Revision, p,
                receipt.AcceptanceReceipt, receipt.AcceptanceId, receipt.ServerId);
        }
        return reply[0];
    }

    internal async Task<ConnectedWindowsDashboardSnapshot> ReadDashboardAsync(BranchSyncScope scope, CancellationToken ct)
    {
        DemandSession(_session.AccessToken);
        if (scope.TenantId != _session.TenantId || scope.UserId != _session.UserId.ToString(CultureInfo.InvariantCulture) ||
            scope.ActivationId != _session.ActivationId || scope.AccessStamp == Guid.Empty)
            throw Denied();
        var data = await _client.ReadConnectedDashboardAsync(_session.AccessToken, scope, ct);
        DemandSession(_session.AccessToken);
        try
        {
            if (data.ValueKind != JsonValueKind.Object || data.EnumerateObject().Select(x => x.Name).Distinct(StringComparer.Ordinal).Count() != data.EnumerateObject().Count() ||
                data.GetProperty("schema_version").GetInt32() != 1 ||
                data.GetProperty("tenant_id").GetString() != scope.TenantId ||
                data.GetProperty("user_id").GetString() != scope.UserId ||
                data.GetProperty("branch_id").GetString() != scope.BranchId ||
                data.GetProperty("scope_revision").GetString() != scope.Revision ||
                !DateOnly.TryParseExact(data.GetProperty("business_date").GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                throw Denied();
            int Count(JsonElement parent, string field)
            {
                var number = parent.GetProperty(field).GetInt32();
                return number >= 0 ? number : throw Denied();
            }
            var inventory = data.GetProperty("inventory");
            var sales = data.GetProperty("sales");
            int? stocked = inventory.ValueKind == JsonValueKind.Null ? null : Count(inventory, "stocked_batches");
            int? expired = inventory.ValueKind == JsonValueKind.Null ? null : Count(inventory, "expired_batches");
            if (expired > stocked) throw Denied();
            bool? shiftsEnabled = null;
            if (data.TryGetProperty("cashier_shifts_enabled", out var shiftPolicy))
                shiftsEnabled = shiftPolicy.ValueKind switch
                {
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    _ => throw Denied(),
                };
            return new(scope.BranchId, date, stocked, expired,
                sales.ValueKind == JsonValueKind.Null ? null : Count(sales, "completed_today"), shiftsEnabled);
        }
        catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException or ArgumentException or JsonException or FormatException or OverflowException)
        {
            throw Denied();
        }
    }

    internal async Task<ConnectedPosCatalog> ReadPosCatalogAsync(BranchSyncScope scope, string location, string search, CancellationToken ct)
    {
        DemandSession(_session.AccessToken);
        if (!scope.CanPostSales || !scope.IncludesLocation(location) || scope.TenantId != _session.TenantId ||
            scope.UserId != _session.UserId.ToString(CultureInfo.InvariantCulture) || scope.ActivationId != _session.ActivationId ||
            search.Length is < 1 or > 120 || string.IsNullOrWhiteSpace(search))
            throw Denied();
        var data = await _client.ReadConnectedPosCatalogAsync(_session.AccessToken, scope, location, search.Trim(), ct);
        DemandSession(_session.AccessToken);
        try
        {
            string Need(JsonElement element, string name)
            {
                var value = element.GetProperty(name).GetString();
                if (string.IsNullOrWhiteSpace(value) || value.Length > 256 || value.Any(char.IsControl))
                    throw Denied();
                return value;
            }
            decimal Amount(JsonElement element, string name) =>
                decimal.TryParse(Need(element, name), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value)
                    && value > 0 && value <= 999999999999m && decimal.Round(value, 4) == value ? value : throw Denied();
            if (data.GetProperty("schema_version").GetInt32() != 1 || Need(data, "tenant_id") != scope.TenantId ||
                Need(data, "user_id") != scope.UserId || Need(data, "branch_id") != scope.BranchId ||
                Need(data, "stock_location_id") != location || Need(data, "scope_revision") != scope.Revision)
                throw Denied();
            if (Need(data, "checkout_protocol") != "connected_checkout_v2") throw Denied();
            var rxAllowed = data.GetProperty("prescription_review_allowed").GetBoolean();
            var items = data.GetProperty("items");
            if (items.GetArrayLength() > 50) throw Denied();
            var ids = new HashSet<string>(StringComparer.Ordinal);
            var rows = new List<ConnectedPosMedicine>();
            foreach (var item in items.EnumerateArray())
            {
                var id = Need(item, "id");
                if (!ids.Add(id)) throw Denied();
                var min = Amount(item, "price_min");
                var max = Amount(item, "price_max");
                if (max < min) throw Denied();
                var prescription = item.GetProperty("prescription_required").GetBoolean();
                if (prescription && !rxAllowed) throw Denied();
                rows.Add(new(id, Need(item, "code"), Need(item, "name"), Need(item, "sale_unit"), Amount(item, "available"), min, max, prescription));
            }
            return new(location, rows, data.GetProperty("has_more").GetBoolean());
        }
        catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException or ArgumentException or JsonException or FormatException or OverflowException)
        {
            throw Denied();
        }
    }

    internal async Task<ConnectedPosReceipt> ReadPosReceiptAsync(BranchSyncScope scope, string location, string sale, string key, CancellationToken ct)
    {
        DemandSession(_session.AccessToken);
        if (!scope.CanPostSales || !scope.IncludesLocation(location) || scope.TenantId != _session.TenantId ||
            scope.UserId != _session.UserId.ToString(CultureInfo.InvariantCulture) || scope.ActivationId != _session.ActivationId ||
            scope.AccessStamp == Guid.Empty || string.IsNullOrWhiteSpace(sale) || sale.Length > 64 || string.IsNullOrWhiteSpace(key) || key.Length > 191) throw Denied();
        var data = await _client.ReadConnectedPosReceiptAsync(_session.AccessToken, scope, location, sale, key, ct);
        DemandSession(_session.AccessToken);
        try { return ConnectedPosReceipt.Parse(data, scope, location, sale, key); }
        catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException or ArgumentException or JsonException or FormatException or OverflowException)
        { throw Denied(); }
    }

    internal async Task<ConnectedPosCustomers> ReadPosCustomersAsync(BranchSyncScope scope, string location, string search, CancellationToken ct)
    {
        DemandSession(_session.AccessToken);
        if (!scope.CanPostSales || !scope.IncludesLocation(location) || scope.TenantId != _session.TenantId ||
            scope.UserId != _session.UserId.ToString(CultureInfo.InvariantCulture) || scope.ActivationId != _session.ActivationId ||
            scope.AccessStamp == Guid.Empty || string.IsNullOrWhiteSpace(search) || search.Length > 120) throw Denied();
        var data = await _client.ReadConnectedPosCustomersAsync(_session.AccessToken, scope, location, search.Trim(), ct);
        DemandSession(_session.AccessToken);
        try
        {
            static string Need(JsonElement e, string name, bool optional = false)
            {
                var f = e.GetProperty(name);
                if (optional && f.ValueKind == JsonValueKind.Null) return "";
                var s = f.GetString();
                if (s is null || (!optional && string.IsNullOrWhiteSpace(s)) || s.Length > 256 || s.Any(char.IsControl)) throw Denied();
                return s;
            }
            static void Unique(JsonElement e)
            {
                if (e.ValueKind != JsonValueKind.Object || e.EnumerateObject().Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != e.EnumerateObject().Count()) throw Denied();
            }
            Unique(data);
            if (data.GetProperty("schema_version").GetInt32() != 1 || Need(data, "tenant_id") != scope.TenantId ||
                Need(data, "user_id") != scope.UserId || Need(data, "branch_id") != scope.BranchId ||
                Need(data, "stock_location_id") != location || Need(data, "scope_revision") != scope.Revision) throw Denied();
            var rows = data.GetProperty("customers");
            if (rows.GetArrayLength() > 50) throw Denied();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var result = new List<ConnectedPosCustomer>();
            foreach (var row in rows.EnumerateArray())
            {
                Unique(row);
                var id = Need(row, "id");
                if (!seen.Add(id)) throw Denied();
                result.Add(new(id, Need(row, "name"), Need(row, "phone", true)));
            }
            return new(result, data.GetProperty("credit_enabled").GetBoolean(), data.GetProperty("has_more").GetBoolean());
        }
        catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException or ArgumentException or JsonException or FormatException or OverflowException)
        {
            throw Denied();
        }
    }

    private void DemandReviewScope(BranchSyncScope scope, string location)
    {
        DemandSession(_session.AccessToken);
        if (!scope.IncludesLocation(location) || scope.TenantId != _session.TenantId ||
            scope.UserId != _session.UserId.ToString(CultureInfo.InvariantCulture) || scope.ActivationId != _session.ActivationId ||
            scope.AccessStamp == Guid.Empty) throw Denied();
    }

    internal async Task<ConnectedSaleReturnSource> ReadSaleReturnSourceAsync(BranchSyncScope scope, string location, string number, CancellationToken ct)
    {
        DemandReviewScope(scope, location);
        if (string.IsNullOrWhiteSpace(number) || number.Length > 120) throw Denied();
        var data = await _client.ReadSaleReturnSourceAsync(_session.AccessToken, scope, location, number.Trim(), ct);
        DemandReviewScope(scope, location);
        return ConnectedReturnContract.SaleReturnSource(data, scope, location, number.Trim());
    }

    internal async Task<ConnectedSaleReturnQuote> ReadSaleReturnQuoteAsync(BranchSyncScope scope, string location, ConnectedSaleReturnSource source,
        IReadOnlyList<(string LineId, decimal Quantity)> lines, CancellationToken ct)
    {
        DemandReviewScope(scope, location);
        if (lines.Count is < 1 or > 100 || lines.Select(x => x.LineId).Distinct(StringComparer.Ordinal).Count() != lines.Count ||
            lines.Any(x => x.Quantity <= 0 || decimal.Round(x.Quantity, 4) != x.Quantity ||
                !source.Lines.Any(y => y.Id == x.LineId && x.Quantity <= y.Remaining))) throw Denied();
        var data = await _client.ReadSaleReturnQuoteAsync(_session.AccessToken, scope, location, source, lines, ct);
        DemandReviewScope(scope, location);
        return ConnectedReturnContract.SaleReturnQuote(data, scope, location, source);
    }

    internal async Task<ConnectedAdministration> ReadAdministrationAsync(BranchSyncScope scope, string location, CancellationToken ct)
    {
        DemandReviewScope(scope, location);
        var data = await _client.ReadAdministrationAsync(_session.AccessToken, scope, location, ct);
        DemandReviewScope(scope, location);
        return ConnectedReturnContract.Administration(data, scope, location);
    }

    internal async Task<ConnectedDetailedReport> ReadDetailedReportAsync(BranchSyncScope scope, string location, string kind,
        DateOnly from, DateOnly to, string? after, CancellationToken ct)
    {
        DemandReviewScope(scope, location);
        if (kind is not ("sales" or "returns" or "purchases" or "movements") ||
            from > to || to.DayNumber - from.DayNumber > 366 || (after is not null && after.Length != 26)) throw Denied();
        var data = await _client.ReadDetailedReportAsync(_session.AccessToken, scope, location, kind, from, to, after, ct);
        DemandReviewScope(scope, location);
        return ConnectedReturnContract.DetailedReport(data, scope, location, kind, from, to, after);
    }

    internal async Task<ConnectedHistoricalFinance> ReadHistoricalFinanceAsync(BranchSyncScope scope, string location, DateOnly from, DateOnly to, CancellationToken ct)
    {
        DemandReviewScope(scope, location);
        if (from > to || to.DayNumber - from.DayNumber > 366) throw Denied();
        var data = await _client.ReadHistoricalFinanceAsync(_session.AccessToken, scope, location, from, to, ct);
        DemandReviewScope(scope, location);
        return ConnectedReturnContract.HistoricalFinance(data, scope, location, from, to);
    }

    internal async Task<ConnectedFinanceSnapshot> ReadFinanceAsync(BranchSyncScope scope, string location, CancellationToken ct)
    {
        DemandReviewScope(scope, location);
        var data = await _client.ReadFinanceAsync(_session.AccessToken, scope, location, ct);
        DemandReviewScope(scope, location);
        return ConnectedReturnContract.Finance(data, scope, location);
    }

    internal async Task<ConnectedTransferSnapshot> ReadTransfersAsync(BranchSyncScope scope, string location, CancellationToken ct)
    {
        DemandReviewScope(scope, location);
        var data = await _client.ReadTransfersAsync(_session.AccessToken, scope, location, ct);
        DemandReviewScope(scope, location);
        return ConnectedReturnContract.Transfers(data, scope, location);
    }

    internal async Task<ConnectedSettlementChoices> ReadSettlementChoicesAsync(BranchSyncScope scope, string location, string kind, string search, CancellationToken ct)
    {
        DemandSession(_session.AccessToken);
        if (!scope.IncludesLocation(location) || scope.TenantId != _session.TenantId ||
            scope.UserId != _session.UserId.ToString(CultureInfo.InvariantCulture) || scope.ActivationId != _session.ActivationId ||
            scope.AccessStamp == Guid.Empty || kind is not ("supplier" or "customer") || string.IsNullOrWhiteSpace(search) || search.Length > 120) throw Denied();
        var data = await _client.ReadConnectedSettlementChoicesAsync(_session.AccessToken, scope, location, kind, search.Trim(), ct);
        DemandSession(_session.AccessToken);
        return ConnectedReturnContract.SettlementChoices(data, scope, location, kind);
    }

    internal async Task<ConnectedPurchaseChoices> ReadPurchaseChoicesAsync(BranchSyncScope scope, string location, string kind, string search, CancellationToken ct)
    {
        DemandSession(_session.AccessToken);
        if (!scope.IncludesLocation(location) || scope.TenantId != _session.TenantId ||
            scope.UserId != _session.UserId.ToString(CultureInfo.InvariantCulture) || scope.ActivationId != _session.ActivationId ||
            scope.AccessStamp == Guid.Empty || kind is not ("supplier" or "medicine") || string.IsNullOrWhiteSpace(search) || search.Length > 120) throw Denied();
        var data = await _client.ReadConnectedPurchaseChoicesAsync(_session.AccessToken, scope, location, kind, search.Trim(), ct);
        DemandSession(_session.AccessToken);
        return ConnectedReturnContract.PurchaseChoices(data, scope, location, kind);
    }

    internal async Task<ConnectedStockSnapshot> ReadStockWorkspaceAsync(BranchSyncScope scope, string location, string search, CancellationToken ct)
    {
        DemandSession(_session.AccessToken);
        if (!scope.IncludesLocation(location) || scope.TenantId != _session.TenantId ||
            scope.UserId != _session.UserId.ToString(CultureInfo.InvariantCulture) || scope.ActivationId != _session.ActivationId ||
            scope.AccessStamp == Guid.Empty || search.Length > 120)
            throw Denied();
        var data = await _client.ReadConnectedStockWorkspaceAsync(_session.AccessToken, scope, location, search.Trim(), ct);
        DemandSession(_session.AccessToken);
        return ConnectedStockSnapshot.Parse(data, scope, location);
    }

    internal async Task<IReadOnlyList<ConnectedReturnSource>> ReadReturnSourcesAsync(BranchSyncScope scope, string location,
        ConnectedPurchaseInvoice invoice, CancellationToken ct)
    {
        DemandSession(_session.AccessToken);
        if (!scope.IncludesLocation(location) || scope.TenantId != _session.TenantId || scope.ActivationId != _session.ActivationId)
            throw Denied();
        var data = await _client.ReadPurchaseSourcesAsync(_session.AccessToken, scope, location, invoice.Id, ct);
        DemandSession(_session.AccessToken);
        return ConnectedReturnContract.Sources(data, scope, location, invoice);
    }

    internal async Task<ConnectedReturnQuote> PreviewReturnAsync(BranchSyncScope scope, string location, ConnectedPurchaseInvoice invoice,
        ConnectedReturnSource source, decimal quantity, bool refundable, CancellationToken ct)
    {
        DemandSession(_session.AccessToken);
        if (!scope.IncludesLocation(location) || scope.TenantId != _session.TenantId || scope.ActivationId != _session.ActivationId ||
            quantity <= 0 || quantity > source.Available || decimal.Round(quantity, 4) != quantity)
            throw Denied();
        var data = await _client.PreviewPurchaseReturnAsync(_session.AccessToken, scope, location, invoice, source, quantity, refundable, ct);
        DemandSession(_session.AccessToken);
        return ConnectedReturnContract.Quote(data, scope, location, quantity);
    }

    private async Task<JsonElement> ReadCorrectionsAsync(BranchSyncScope scope, string location, string? invoice, string? draft, CancellationToken ct)
    {
        DemandSession(_session.AccessToken);
        if (!scope.IncludesLocation(location) || scope.TenantId != _session.TenantId || scope.ActivationId != _session.ActivationId ||
            scope.UserId != _session.UserId.ToString(CultureInfo.InvariantCulture) || scope.AccessStamp == Guid.Empty)
            throw Denied();
        var data = await _client.ReadConnectedCorrectionsAsync(_session.AccessToken, scope, location, invoice, draft, ct);
        DemandSession(_session.AccessToken);
        return data;
    }

    internal async Task<ConnectedCorrectionOriginal> ReadCorrectionOriginalAsync(BranchSyncScope scope, string location, ConnectedPurchaseInvoice invoice, CancellationToken ct) =>
        ConnectedReturnContract.CorrectionOriginal(await ReadCorrectionsAsync(scope, location, invoice.Id, null, ct), scope, location, invoice);

    internal async Task<IReadOnlyList<ConnectedCorrectionChoice>> ReadCorrectionChoicesAsync(BranchSyncScope scope, string location, CancellationToken ct) =>
        ConnectedReturnContract.CorrectionChoices(await ReadCorrectionsAsync(scope, location, null, null, ct), scope, location);

    internal async Task<ConnectedCorrectionDraft> ReadCorrectionDraftAsync(BranchSyncScope scope, string location, string draft, CancellationToken ct) =>
        ConnectedReturnContract.CorrectionDraft(await ReadCorrectionsAsync(scope, location, null, draft, ct), scope, location, draft);

    internal async Task<ConnectedCorrectionMedicineResults> SearchCorrectionMedicinesAsync(BranchSyncScope scope, string location,
        string draft, string search, CancellationToken ct)
    {
        DemandSession(_session.AccessToken);
        if (!scope.IncludesLocation(location) || scope.TenantId != _session.TenantId || scope.ActivationId != _session.ActivationId ||
            scope.UserId != _session.UserId.ToString(CultureInfo.InvariantCulture) || scope.AccessStamp == Guid.Empty ||
            string.IsNullOrWhiteSpace(search) || search.Length > 120)
            throw Denied();
        var data = await _client.SearchConnectedCorrectionMedicinesAsync(_session.AccessToken, scope, location, draft, search.Trim(), ct);
        DemandSession(_session.AccessToken);
        return ConnectedReturnContract.CorrectionMedicines(data, scope, location, draft);
    }

    private void DemandSession(string token)
    {
        if (!string.Equals(token, _session.AccessToken, StringComparison.Ordinal) ||
            _session.ExpiresAt <= DateTimeOffset.UtcNow)
            throw Denied();
    }

    private static CloudSyncAuthorizationException Denied() =>
        new("Connected session or current branch selection is unavailable. Retain pending transactions and sign in again.");

    public void Dispose()
    {
        _client.Dispose();
        _ownedPreviewHttp?.Dispose();
    }
}

public sealed record ConnectedBranchChoice(string Id, string Name);

public sealed record ConnectedWindowsDashboardSnapshot(string BranchId, DateOnly BusinessDate, int? StockedBatches, int? ExpiredBatches, int? CompletedToday, bool? CashierShiftsEnabled = null);

public sealed record ConnectedPosMedicine(string Id, string Code, string Name, string Unit, decimal Available, decimal PriceMin, decimal PriceMax, bool PrescriptionRequired = false);
public sealed record ConnectedPosCatalog(string LocationId, IReadOnlyList<ConnectedPosMedicine> Items, bool HasMore);

public sealed record ConnectedPosCustomer(string Id, string Name, string Phone)
{
    public string Label => string.IsNullOrEmpty(Phone) ? Name : Name + " · " + Phone;
}
public sealed record ConnectedPosCustomers(IReadOnlyList<ConnectedPosCustomer> Customers, bool CreditEnabled, bool HasMore);
