using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace BusinessOS.Pharmacy.Licensing;

/// <summary>
/// Authenticated preview only. A catalog response is not an offline grant
/// and cannot authorize queries, transactions or synchronization.
/// </summary>
public sealed class DesktopBranchCatalogClient(
    HttpClient http, IUserSessionStore sessions, ISignedDesktopSessionVerifier verifier)
{
    private static readonly Uri Endpoint = new("https://darmaltoon.com/api/v1/desktop/access/branch-scope");
    private const int MaxBytes = 256 * 1024;

    public Task<DesktopBranchCatalog> ReadAsync(CancellationToken cancellationToken = default) =>
        ReadAsync(Endpoint, null, null, (data, user) => Parse(data, user.TenantId, user.UserId), cancellationToken);

    /// <summary>Fresh online assignment and current role permission for a single LAN read; never an offline grant.</summary>
    public Task<DesktopBranchInventoryAccess> ReadInventoryAccessAsync(CancellationToken cancellationToken = default) =>
        ReadAsync(Endpoint, null, null, (data, user) =>
        {
            var catalog = Parse(data, user.TenantId, user.UserId);
            var allowed = false;
            var permissions = new HashSet<string>(StringComparer.Ordinal);
            foreach (var value in data.GetProperty("permissions").EnumerateArray())
            {
                var permission = Id(value);
                if (!permissions.Add(permission))
                    throw new CryptographicException("Duplicate role permission in branch scope.");
                allowed |= permission == "inventory.status";
            }
            return new DesktopBranchInventoryAccess(catalog, allowed && user.Permissions.Contains("inventory.status"),
                user.ActivationId, user.DeviceId);
        }, cancellationToken);

    /// <summary>Explicit online acquisition. Ordinary catalog reads never send the activation lease.</summary>
    public async Task<DesktopBranchCatalog> RefreshOfflineGrantAsync(
        IActivationStore activations, IOnlineBranchGrantSink sink, CancellationToken cancellationToken = default)
    {
        var activation = await activations.LoadAsync(cancellationToken)
            ?? throw new InvalidOperationException("A current Windows activation is required.");
        return await ReadAsync(Endpoint, null, null, (data, user) => Parse(data, user.TenantId, user.UserId),
            cancellationToken, grantActivation: activation, afterVerified: async (data, user, catalog, ct) =>
            {
                var current = await activations.LoadAsync(ct);
                if (current is null || !string.Equals(activation.LeaseToken, current.LeaseToken, StringComparison.Ordinal) ||
                    current.DeviceId != activation.DeviceId || current.Entitlement.TenantId != catalog.TenantId ||
                    current.Entitlement.ActivationId != user.User.ActivationId)
                    throw new CryptographicException("The activation changed during branch grant acquisition.");

                var currentSession = await sessions.LoadAsync(ct);
                if (currentSession is null || !string.Equals(user.AccessToken, currentSession.AccessToken, StringComparison.Ordinal))
                    throw new CryptographicException("The pharmacy sign-in changed during branch grant acquisition.");

                if (!data.TryGetProperty("offline_authorized", out var allowed) ||
                    allowed.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    throw new CryptographicException("The authority did not return an offline grant decision.");
                if (!allowed.GetBoolean())
                {
                    sink.DenyOnlineGrant(catalog.TenantId, user.User.ActivationId, user.User.DeviceId);
                    return;
                }
                var grant = data.GetProperty("offline_grant").GetString();
                if (string.IsNullOrWhiteSpace(grant) || grant.Length > MaxBytes)
                    throw new CryptographicException("The authorized offline branch grant is missing or invalid.");
                sink.SaveOnlineCatalogGrant(grant, activation.LeaseToken, user.AccessToken, catalog);
            });
    }

    public Task<DesktopBranchFinancialRead> ReadFinancialAsync(DesktopBranchSelection selection, DateOnly from, DateOnly to,
        CancellationToken cancellationToken = default)
    {
        if (to < from || to.DayNumber - from.DayNumber > 366)
            throw new ArgumentException("Choose a financial report period of up to 366 days.");
        var (branch, stamp) = DemandSelection(selection);
        var target = BranchEndpoint(branch, "financial-report",
            FormattableString.Invariant($"?from={from:yyyy-MM-dd}&to={to:yyyy-MM-dd}"));
        return ReadAsync(target, selection.Catalog.Revision, selection.Catalog, (data, _user) =>
        {
            ConfirmReadScope(data, selection, branch, stamp);
            if (Text(data, "from", 10) != from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ||
                Text(data, "to", 10) != to.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
                throw new CryptographicException("The returned dates do not match the requested branch report.");
            var totals = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var property in data.GetProperty("total").EnumerateObject())
            {
                var key = property.Name;
                if (key is "unvalued_transfer_lines" or "unposted_sales" or "non_afn_lines")
                {
                    if (property.Value.ValueKind != JsonValueKind.Number || !property.Value.TryGetInt64(out var count) || count < 0 ||
                        !totals.TryAdd(key, count.ToString(CultureInfo.InvariantCulture)))
                        throw new CryptographicException("Invalid branch report count.");
                }
                else if (key is "revenue" or "cogs" or "gross_profit" or "expenses" or "net_income" or "cash_balance" or
                    "physical_stock_value" or "in_transit_value" or "total_stock_value" or "sale_receivables")
                {
                    var value = property.Value.ValueKind == JsonValueKind.String ? property.Value.GetString() : null;
                    if (value is not { Length: > 0 and <= 40 } ||
                        !decimal.TryParse(value, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                            CultureInfo.InvariantCulture, out _) || !totals.TryAdd(key, value))
                        throw new CryptographicException("Invalid AFN amount in branch report.");
                }
            }
            return new DesktopBranchFinancialRead(branch, from, to,
                new System.Collections.ObjectModel.ReadOnlyDictionary<string, string>(totals));
        }, cancellationToken);
    }

    public Task<IReadOnlyList<DesktopBranchTransferRead>> ReadTransfersAsync(
        DesktopBranchSelection selection, CancellationToken cancellationToken = default)
    {
        var (branch, stamp) = DemandSelection(selection);
        return ReadAsync<IReadOnlyList<DesktopBranchTransferRead>>(BranchEndpoint(branch, "transfers", ""),
            selection.Catalog.Revision, selection.Catalog, (data, _) =>
            {
                ConfirmReadScope(data, selection, branch, stamp);
                var rows = data.GetProperty("rows").EnumerateArray().Select(row => new DesktopBranchTransferRead(
                    Id(row.GetProperty("id")), Text(row, "side", 12), Text(row, "status", 32))).ToArray();
                if (rows.Length > 100 || rows.Any(row => row.Side is not ("inbound" or "outbound")))
                    throw new CryptographicException("Invalid transfer read model.");
                return Array.AsReadOnly(rows);
            }, cancellationToken);
    }

    public Task<DesktopBranchTransferDetail> ReadTransferAsync(
        DesktopBranchSelection selection, string transferId, CancellationToken cancellationToken = default)
    {
        if (!IsIdentifier(transferId))
            throw new ArgumentException("Select a valid transfer.", nameof(transferId));
        var (branch, stamp) = DemandSelection(selection);
        return ReadAsync(BranchEndpoint(branch, "transfers/" + Uri.EscapeDataString(transferId), ""),
            selection.Catalog.Revision, selection.Catalog, (data, _user) =>
            {
                ConfirmReadScope(data, selection, branch, stamp);
                var side = Text(data, "side", 12);
                var status = Text(data, "status", 32);
                var array = data.GetProperty("lines");
                if (Id(data.GetProperty("id")) != transferId || side is not ("inbound" or "outbound") ||
                    array.ValueKind != JsonValueKind.Array || array.GetArrayLength() > 100)
                    throw new CryptographicException("Invalid scoped transfer detail.");
                var seen = new HashSet<string>(StringComparer.Ordinal);
                var lines = array.EnumerateArray().Select(row =>
                {
                    var id = Id(row.GetProperty("id"));
                    var name = row.GetProperty("medicine_name");
                    var label = name.ValueKind == JsonValueKind.Null ? null : Text(row, "medicine_name", 255);
                    var quantity = ReadTransferQuantity(row, "quantity");
                    var received = ReadTransferQuantity(row, "received_quantity");
                    if (!seen.Add(id) || quantity <= 0m || received > quantity)
                        throw new CryptographicException("Invalid scoped transfer quantity.");
                    return new DesktopBranchTransferDetailLine(id, label, quantity, received);
                }).ToArray();
                return new DesktopBranchTransferDetail(transferId, side, status, Array.AsReadOnly(lines));
            }, cancellationToken);
    }

    private static decimal ReadTransferQuantity(JsonElement row, string property)
    {
        var text = Text(row, property, 24);
        if (!decimal.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value) ||
            value < 0m || value >= 1000000000000m || decimal.Round(value, 4) != value)
            throw new CryptographicException("Invalid scoped transfer quantity.");
        return value;
    }

    /// <summary>Online only. The caller must retain actionKey until the result is reconciled.</summary>
    public Task<DesktopBranchTransferStatus> RequestTransferAsync(DesktopBranchSelection selection, string actionKey,
        string sourceLocation, string destinationLocation, IReadOnlyList<DesktopBranchTransferLine> lines,
        string? notes = null, CancellationToken cancellationToken = default)
    {
        var (branch, stamp) = DemandSelection(selection);
        if (!selection.Catalog.Locations.Any(item => item.Id == sourceLocation && item.BranchId == branch) ||
            !selection.Catalog.Locations.Any(item => item.Id == destinationLocation) || sourceLocation == destinationLocation ||
            notes is { Length: > 1000 })
            throw new UnauthorizedAccessException("Choose an assigned source and destination before requesting a transfer.");
        var payload = new
        {
            action_key = ActionKey(actionKey),
            source_location_id = sourceLocation,
            destination_location_id = destinationLocation,
            notes,
            lines = ValidLines(lines).Select(row => new { source_batch_id = row.Id, quantity = FormatQuantity(row.Quantity) }).ToArray(),
        };

        return PostTransferAsync(selection, branch, stamp, "transfers", payload, cancellationToken);
    }

    public Task<DesktopBranchTransferStatus> TransitionTransferAsync(DesktopBranchSelection selection, string transferId,
        DesktopBranchTransferAction action, string actionKey, IReadOnlyList<DesktopBranchTransferLine> receipts,
        CancellationToken cancellationToken = default)
    {
        var (branch, stamp) = DemandSelection(selection);
        var routeAction = action switch
        {
            DesktopBranchTransferAction.Approve => "approve",
            DesktopBranchTransferAction.Cancel => "cancel",
            DesktopBranchTransferAction.Dispatch => "dispatch",
            DesktopBranchTransferAction.Receive => "receive",
            _ => throw new ArgumentOutOfRangeException(nameof(action)),
        };
        if (!IsIdentifier(transferId) || (action != DesktopBranchTransferAction.Receive && receipts.Count != 0))
            throw new ArgumentException("Invalid transfer transition.");
        var selectedReceipts = action == DesktopBranchTransferAction.Receive ? ValidLines(receipts) : receipts;
        var lines = selectedReceipts.Select(row => new { line_id = row.Id, quantity = FormatQuantity(row.Quantity) }).ToArray();
        return PostTransferAsync(selection, branch, stamp, "transfers/" + Uri.EscapeDataString(transferId) + "/" + routeAction,
            new { action_key = ActionKey(actionKey), lines }, cancellationToken, transferId);
    }

    private Task<DesktopBranchTransferStatus> PostTransferAsync(DesktopBranchSelection selection, string branch, long stamp,
        string route, object payload, CancellationToken ct, string? expectedId = null)
    {
        return ReadAsync(BranchEndpoint(branch, route, ""), selection.Catalog.Revision, selection.Catalog, (data, _) =>
        {
            var transfer = Id(data.GetProperty("id"));
            if (!selection.IsCurrent(branch, stamp) ||
                (expectedId is not null && expectedId != transfer))
                throw new CryptographicException("Branch changed. Reconcile this transfer using its original action key.");
            return new DesktopBranchTransferStatus(transfer, Text(data, "status", 32));
        }, ct, payload);
    }

    private static string ActionKey(string key) =>
        IsIdentifier(key) && key.Length <= 100 ? key : throw new ArgumentException("A valid original transfer action key is required.");

    private static bool IsIdentifier(string value) =>
        value is { Length: > 0 and <= 128 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.');

    private static IReadOnlyList<DesktopBranchTransferLine> ValidLines(IReadOnlyList<DesktopBranchTransferLine> input)
    {
        if (input.Count is < 1 or > 100 || input.Any(row => !IsIdentifier(row.Id) || row.Id.Length > 26 ||
                row.Quantity <= 0 || row.Quantity >= 1000000000000m || decimal.Round(row.Quantity, 4) != row.Quantity) ||
            input.Select(row => row.Id).Distinct(StringComparer.Ordinal).Count() != input.Count)
            throw new ArgumentException("Transfer lines require unique IDs and positive quantities with at most four decimals.");
        return input;
    }

    private static string FormatQuantity(decimal quantity) => quantity.ToString("0.####", CultureInfo.InvariantCulture);

    private static (string Branch, long Stamp) DemandSelection(DesktopBranchSelection selection) => selection.Capture();

    private static Uri BranchEndpoint(string branch, string path, string query) =>
        new(Endpoint, "/api/v1/desktop/branches/" + Uri.EscapeDataString(branch) + "/" + path + query);

    private static void ConfirmReadScope(JsonElement data, DesktopBranchSelection selection, string branch, long stamp)
    {
        if (!selection.IsCurrent(branch, stamp) || Text(data, "branch_id", 128) != branch ||
            Text(data, "scope_revision", 64) != selection.Catalog.Revision)
            throw new CryptographicException("Branch choice or access changed during the read.");
    }

    private async Task<T> ReadAsync<T>(Uri endpoint, string? revision, DesktopBranchCatalog? expected,
        Func<JsonElement, BusinessOS.Pharmacy.Domain.Authentication.UserSessionSnapshot, T> parse, CancellationToken cancellationToken, object? payload = null,
        ActivationState? grantActivation = null, Func<JsonElement, DesktopSessionState, T, CancellationToken, Task>? afterVerified = null)
    {
        var cached = await sessions.LoadAsync(cancellationToken)
            ?? throw new InvalidOperationException("An online pharmacy sign-in is required.");
        if (string.IsNullOrWhiteSpace(cached.AccessToken) || cached.AccessToken.Length > 8192)
            throw new CryptographicException("The stored pharmacy sign-in is invalid.");

        var user = verifier.Verify(cached.AccessToken);
        var now = DateTimeOffset.UtcNow;
        if (user.ExpiresAt <= now || user.IssuedAt > now.AddMinutes(2) ||
            user.TenantId != cached.User.TenantId || user.UserId != cached.User.UserId ||
            user.ActivationId != cached.User.ActivationId || user.DeviceId != cached.User.DeviceId)
            throw new CryptographicException("The stored pharmacy sign-in is expired or mismatched.");

        var sessionBinding = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(cached.AccessToken)));
        if (expected is not null && (expected.TenantId != user.TenantId || expected.UserId != user.UserId ||
            expected.SessionBinding != sessionBinding))
            throw new CryptographicException("The branch selection no longer matches the signed-in user.");
        using var request = new HttpRequestMessage(payload is null ? HttpMethod.Get : HttpMethod.Post, endpoint);
        if (payload is not null) request.Content = JsonContent.Create(payload);
        request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true, NoStore = true };
        if (revision is not null)
        {
            if (revision.Length != 64 || revision.Any(ch => ch is not (>= 'a' and <= 'f' or >= '0' and <= '9')))
                throw new CryptographicException("The branch revision is invalid.");
            request.Headers.Add("X-Darmaltoon-Branch-Scope", revision);
        }
        if (grantActivation is not null)
        {
            if (endpoint != Endpoint || payload is not null || grantActivation.DeviceId != user.DeviceId ||
                grantActivation.Entitlement.TenantId != user.TenantId || grantActivation.Entitlement.ActivationId != user.ActivationId ||
                !grantActivation.Entitlement.IsOfflineLeaseValidAt(now) || string.IsNullOrWhiteSpace(grantActivation.LeaseToken) ||
                grantActivation.LeaseToken.Length > 8192)
                throw new CryptographicException("The activation does not belong to the signed-in Windows session.");
            request.Headers.Add("X-Darmaltoon-Activation-Lease", grantActivation.LeaseToken);
        }
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", cached.AccessToken);
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (response.RequestMessage?.RequestUri != endpoint)
            throw new CryptographicException("Unexpected branch scope endpoint.");
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException("The authenticated branch catalog is not available.");
        if (response.Content.Headers.ContentLength > MaxBytes)
            throw new InvalidOperationException("The branch catalog exceeds its size limit.");

        await using var body = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var buffer = new MemoryStream();
        var chunk = new byte[4096];
        int read;
        while ((read = await body.ReadAsync(chunk.AsMemory(), cancellationToken)) > 0)
        {
            if (buffer.Length + read > MaxBytes)
                throw new InvalidOperationException("The branch catalog exceeds its size limit.");
            buffer.Write(chunk, 0, read);
        }

        using var document = JsonDocument.Parse(buffer.ToArray(), new JsonDocumentOptions { MaxDepth = 16 });

        // Do not retain a response obtained for a session replaced mid-flight.
        var current = await sessions.LoadAsync(cancellationToken);
        if (current is null || !string.Equals(cached.AccessToken, current.AccessToken, StringComparison.Ordinal) ||
            user.ExpiresAt <= DateTimeOffset.UtcNow)
            throw new CryptographicException("The pharmacy sign-in changed during branch discovery.");

        var data = document.RootElement.GetProperty("data");
        var parsed = parse(data, user);
        if (parsed is DesktopBranchCatalog catalog)
            parsed = (T)(object)(catalog with { SessionBinding = sessionBinding });
        else if (parsed is DesktopBranchInventoryAccess inventory)
            parsed = (T)(object)(inventory with { Catalog = inventory.Catalog with { SessionBinding = sessionBinding } });
        if (afterVerified is not null)
            await afterVerified(data, current, parsed, cancellationToken);
        return parsed;
    }

    private static DesktopBranchCatalog Parse(JsonElement data, string tenant, string user)
    {
        var mode = Text(data, "mode", 10);
        var revision = Text(data, "revision", 64);
        if (data.GetProperty("schema_version").GetInt32() != 1 || Text(data, "tenant_id", 128) != tenant ||
            Text(data, "user_id", 128) != user || mode is not ("all" or "assigned") ||
            Text(data, "enforcement", 32) != "preview_only" ||
            revision.Length != 64 || revision.Any(ch => ch is not (>= 'a' and <= 'f' or >= '0' and <= '9')))
            throw new CryptographicException("The branch scope does not match this signed-in user.");

        var branchIds = Identifiers(data.GetProperty("branch_ids"));
        var locationIds = Identifiers(data.GetProperty("location_ids"));
        var branches = data.GetProperty("branches").EnumerateArray()
            .Select(row => new DesktopBranchChoice(Id(row.GetProperty("id")), Text(row, "code", 64), Text(row, "name", 200))).ToArray();
        var locations = data.GetProperty("locations").EnumerateArray()
            .Select(row => new DesktopBranchLocation(Id(row.GetProperty("id")), Id(row.GetProperty("branch_id")))).ToArray();
        if (branches.Length != branchIds.Count || locations.Length != locationIds.Count ||
            !branchIds.SetEquals(branches.Select(x => x.Id)) || !locationIds.SetEquals(locations.Select(x => x.Id)) ||
            locations.Any(x => !branchIds.Contains(x.BranchId)))
            throw new CryptographicException("The branch catalog contains unexpected or inconsistent assignments.");

        return new DesktopBranchCatalog(tenant, user, revision, Array.AsReadOnly(branches), Array.AsReadOnly(locations));
    }

    private static string Text(JsonElement row, string field, int max) =>
        row.GetProperty(field).GetString() is { Length: > 0 } value && value.Length <= max &&
        !value.Any(char.IsControl) ? value : throw new CryptographicException("Invalid branch catalog field.");

    private static string Id(JsonElement item) =>
        item.GetString() is { Length: > 0 and <= 128 } value &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.') ? value
            : throw new CryptographicException("Invalid branch catalog identifier.");

    private static HashSet<string> Identifiers(JsonElement array)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in array.EnumerateArray())
            if (!set.Add(Id(item)))
                throw new CryptographicException("Duplicate branch catalog identifier.");
        return set;
    }
}

public interface IOnlineBranchGrantSink
{
    void SaveOnlineCatalogGrant(string signedGrant, string activationLease, string accessToken, DesktopBranchCatalog catalog);
    void DenyOnlineGrant(string tenantId, string activationId, string deviceId);
}

public sealed record DesktopBranchFinancialRead(string BranchId, DateOnly From, DateOnly To, IReadOnlyDictionary<string, string> Totals);
public sealed record DesktopBranchTransferRead(string Id, string Side, string Status);
public sealed record DesktopBranchTransferStatus(string Id, string Status);
public sealed record DesktopBranchTransferDetail(string Id, string Side, string Status, IReadOnlyList<DesktopBranchTransferDetailLine> Lines);
public sealed record DesktopBranchTransferDetailLine(string Id, string? MedicineName, decimal Quantity, decimal ReceivedQuantity);
public sealed record DesktopBranchTransferLine(string Id, decimal Quantity);
public enum DesktopBranchTransferAction { Approve, Cancel, Dispatch, Receive }

public sealed record DesktopBranchInventoryAccess(DesktopBranchCatalog Catalog, bool CanReadInventory, string ActivationId, string DeviceId);

public sealed record DesktopBranchChoice(string Id, string Code, string Name);
public sealed record DesktopBranchLocation(string Id, string BranchId);
public sealed record DesktopBranchCatalog(string TenantId, string UserId, string Revision,
    IReadOnlyList<DesktopBranchChoice> Branches, IReadOnlyList<DesktopBranchLocation> Locations)
{
    internal string? SessionBinding { get; init; }
}

/// <summary>Transient selection display only; creates no operational scope or local grant.</summary>
public sealed class DesktopBranchSelection
{
    private readonly object _gate = new();
    private DesktopBranchChoice? _selected;
    private long _selectionVersion;
    private bool _invalidated;

    public DesktopBranchSelection(DesktopBranchCatalog catalog)
    {
        Catalog = catalog;
        _selected = catalog.Branches.Count == 1 ? catalog.Branches[0] : null;
    }

    public DesktopBranchCatalog Catalog { get; }
    public DesktopBranchChoice? Selected { get { lock (_gate) return _selected; } }
    public long SelectionVersion { get { lock (_gate) return _selectionVersion; } }

    public void Select(string branchId)
    {
        lock (_gate)
        {
            if (_invalidated) throw new InvalidOperationException("Refresh the branch catalog before selecting a branch.");
            var choice = Catalog.Branches.SingleOrDefault(branch => branch.Id == branchId)
                ?? throw new InvalidOperationException("The branch is not assigned to the signed-in user.");
            if (_selected != choice)
            {
                _selectionVersion++;
                _selected = choice;
            }
        }
    }

    // A replaced catalog can never authorize a delayed response, even when the
    // new catalog has the same branch ID and revision.
    public void Invalidate()
    {
        lock (_gate)
        {
            _invalidated = true;
            _selected = null;
            _selectionVersion++;
        }
    }

    internal (string Branch, long Stamp) Capture()
    {
        lock (_gate)
        {
            if (_invalidated || _selected is not { } branch || !Catalog.Branches.Contains(branch))
                throw new InvalidOperationException("Select a currently assigned branch.");
            return (branch.Id, _selectionVersion);
        }
    }

    internal bool IsCurrent(string branch, long stamp)
    {
        lock (_gate)
            return !_invalidated && _selected?.Id == branch && _selectionVersion == stamp;
    }
}
