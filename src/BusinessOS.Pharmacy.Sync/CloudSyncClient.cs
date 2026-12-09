using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Authentication;
using System.Text.Json;
using System.Text.Json.Serialization;
using BusinessOS.Pharmacy.Application.Abstractions.Sync;

namespace BusinessOS.Pharmacy.Sync;

public sealed record BranchServerBatchIdentity(string Revision, string BranchId, string StockLocationId, string ServerBatchId);

public interface IBranchBatchIdentitySource
{
    Task<BranchServerBatchIdentity> ReadBranchBatchIdentityAsync(string accessToken, BranchSyncScope scope,
        string locationId, string batchId, CancellationToken cancellationToken = default);
}

public sealed partial class CloudSyncClient : ICloudSyncTransport, IBranchCloudSyncTransport, IBranchBatchIdentitySource, IBranchBatchApprovalTransport, IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions =
        new(JsonSerializerDefaults.Web);

    private readonly HttpClient _httpClient;
    private readonly CloudSyncOptions _options;
    private readonly bool _ownsClient;

    public CloudSyncClient(
        CloudSyncOptions options,
        HttpMessageHandler? handler = null)
    {
        options.Validate();
        _options = options;
        _ownsClient = true;
        _httpClient = handler is null
            ? new HttpClient(CreateDefaultHandler(options), disposeHandler: true)
            : new HttpClient(handler, disposeHandler: true);
        _httpClient.BaseAddress = new Uri(options.BaseUrl, UriKind.Absolute);
        _httpClient.Timeout = TimeSpan.FromSeconds(options.TimeoutSeconds);
        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Darmaltoon-Pharmacy-Desktop/1.0");
    }

    public CloudSyncClient(
        HttpClient httpClient,
        CloudSyncOptions options)
    {
        options.Validate();
        _options = options;
        _httpClient = httpClient;
        _ownsClient = false;

        if (_httpClient.BaseAddress is null)
            _httpClient.BaseAddress = new Uri(options.BaseUrl, UriKind.Absolute);
        _httpClient.Timeout = TimeSpan.FromSeconds(options.TimeoutSeconds);
    }

    private static SocketsHttpHandler CreateDefaultHandler(CloudSyncOptions options) =>
        new()
        {
            AllowAutoRedirect = false,
            AutomaticDecompression =
                DecompressionMethods.GZip |
                DecompressionMethods.Deflate |
                DecompressionMethods.Brotli,
            ConnectTimeout = TimeSpan.FromSeconds(Math.Min(5, options.TimeoutSeconds)),
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            MaxConnectionsPerServer = 8,
            EnableMultipleHttp2Connections = true,
            SslOptions = new()
            {
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
            },
        };

    public async Task<CloudSyncPlatformPolicy> GetPolicyAsync(
        string accessToken,
        CancellationToken cancellationToken = default)
    {
        using var request = CreateRequest(
            HttpMethod.Get,
            _options.StatusPath,
            accessToken);

        using var response = await SendAsync(request, cancellationToken);
        var envelope = await response.Content.ReadFromJsonAsync<PolicyEnvelope>(
            JsonOptions,
            cancellationToken)
            ?? throw new CloudSyncTransportException(
                "The BusinessOS sync server returned an empty policy response.",
                retryable: true);

        return new CloudSyncPlatformPolicy(
            envelope.Data.Enabled,
            envelope.Data.ManagedBy,
            envelope.Data.Message,
            envelope.ServerTime);
    }

    public Task<IReadOnlyList<CloudSyncPushAcknowledgement>> PushAsync(
        string accessToken, IReadOnlyList<CloudSyncOutboxItem> events, CancellationToken cancellationToken = default) =>
        PushCoreAsync(accessToken, events, null, cancellationToken);

    public Task<IReadOnlyList<CloudSyncPushAcknowledgement>> PushBranchAsync(
        string accessToken, string revision, IReadOnlyList<CloudSyncOutboxItem> events, CancellationToken cancellationToken = default) =>
        PushCoreAsync(accessToken, events, BranchSyncScope.RequireRevision(revision), cancellationToken);

    public async Task<CloudSyncPushAcknowledgement> PushPurchaseCommandAsync(
        string accessToken, NativePurchaseCommand command,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        var results = await PushCoreAsync(accessToken, [command.Event], command.ScopeRevision, cancellationToken);
        if (results.Count != 1 || results[0].IdempotencyKey != command.Event.IdempotencyKey ||
            (results[0].Status == "accepted" && string.IsNullOrWhiteSpace(results[0].ServerId)))
            throw new CloudSyncTransportException("Unknown purchase command acknowledgement. Retain the original request.", true);
        return results[0];
    }

    internal Task<IReadOnlyList<CloudSyncPushAcknowledgement>> PushProvenBranchAsync(
        string accessToken, string revision, CloudSyncOutboxItem item,
        Func<string, JsonElement, (string Token, string Signature)> signChallenge, CancellationToken ct) =>
        PushCoreAsync(accessToken, [item], BranchSyncScope.RequireRevision(revision), ct, signChallenge);

    private async Task<IReadOnlyList<CloudSyncPushAcknowledgement>> PushCoreAsync(
        string accessToken, IReadOnlyList<CloudSyncOutboxItem> events, string? revision, CancellationToken cancellationToken,
        Func<string, JsonElement, (string Token, string Signature)>? signChallenge = null)
    {
        if (events.Any(x => x.EventType is "connected.purchase.receive.v1" or "mobile.customer.payment" or "mobile.supplier.payment" or "mobile.inventory.write_off" or "mobile.branch.sale.return" or "connected.branch.transfer.request.v1" or "connected.branch.transfer.transition.v1" or "mobile.cashier.shift" or "mobile.branch.closing.transition" or "connected.expense.post.v1" or "connected.expense.reverse.v1" or "connected.settings.profile.v1") &&
            (signChallenge is null || _options.PushPath != "/api/v2/desktop/sync/push" || revision is null || events.Count != 1))
            throw new CloudSyncAuthorizationException("Connected receiving requires device-proven online authority.");
        if (events.Any(x => x.EventType is "purchase.return.v1" or "purchase.correction.v1" or "purchase.correction.complete.v1") &&
            (revision is null || events.Count != 1))
            throw new CloudSyncTransportException("Purchase command requires an explicit current branch scope.", true);
        if (events.Count == 0)
            return [];

        var scopedAdjustments = new Dictionary<string, string>(StringComparer.Ordinal);
        var payloadEvents = new List<PushEvent>(events.Count);
        foreach (var item in events)
        {
            using var document = JsonDocument.Parse(item.PayloadJson);
            if (IsBranchAdjustment(item.EventType, document.RootElement))
            {
                if (revision is null)
                    throw new CloudSyncAuthorizationException("A scoped inventory adjustment cannot use legacy sync.");
                RequireUniqueFields(document.RootElement);
                var protocol = ReadIdentity(document.RootElement, "protocol", 64);
                if ((protocol != "branch_inventory_adjustment_v1" &&
                    (protocol != "connected_online_adjustment_v1" || signChallenge is null || _options.PushPath != "/api/v2/desktop/sync/push")) ||
                    ReadIdentity(document.RootElement, "idempotency_key", 191) != item.IdempotencyKey ||
                    !scopedAdjustments.TryAdd(item.IdempotencyKey, ReadIdentity(document.RootElement, "local_id", 128)))
                    throw InvalidPushResponse();
            }
            payloadEvents.Add(new PushEvent(
                item.IdempotencyKey,
                item.EventType == "sale.completed" &&
                    document.RootElement.ValueKind == JsonValueKind.Object &&
                    document.RootElement.TryGetProperty("walk_in_adjustment_v1", out _)
                        ? "sale.walk_in_adjusted.v1"
                        : item.EventType,
                document.RootElement.Clone()));
        }

        if (scopedAdjustments.Count > 0 &&
            payloadEvents.Select(item => item.IdempotencyKey).Distinct(StringComparer.Ordinal).Count() != payloadEvents.Count)
            throw InvalidPushResponse();

        using var request = CreateRequest(
            HttpMethod.Post,
            _options.PushPath,
            accessToken, revision);
        if (signChallenge is not null)
        {
            if (revision is null || payloadEvents.Count != 1 ||
                payloadEvents[0].EventType is not ("sale.completed" or "purchase.return.v1" or "purchase.correction.v1" or "purchase.correction.complete.v1" or "connected.purchase.receive.v1" or "mobile.customer.payment" or "mobile.supplier.payment" or "mobile.inventory.write_off" or "mobile.branch.sale.return" or "connected.branch.transfer.request.v1" or "connected.branch.transfer.transition.v1" or "mobile.cashier.shift" or "mobile.branch.closing.transition" or "connected.expense.post.v1" or "connected.expense.reverse.v1" or "connected.settings.profile.v1" or "inventory.adjusted") ||
                _options.PushPath != "/api/v2/desktop/sync/push")
                throw new CloudSyncAuthorizationException("Only one supported scoped Windows operation may use this proof protocol.");
            // Serialize exactly once, hash those bytes, and send the identical bytes.
            var body = JsonSerializer.SerializeToUtf8Bytes(new PushRequest(payloadEvents), JsonOptions);
            if (body.Length > 1024 * 1024)
                throw new CloudSyncTransportException("Connected sale request exceeds the supported size.", false);
            var digest = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(body));
            using var challengeRequest = CreateRequest(HttpMethod.Post, "/api/v2/desktop/sync/push/challenge", accessToken, revision);
            challengeRequest.Content = JsonContent.Create(new { body_sha256 = digest }, options: JsonOptions);
            using var challengeResponse = await SendAsync(challengeRequest, cancellationToken);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(_options.TimeoutSeconds));
            using var stream = await challengeResponse.Content.ReadAsStreamAsync(deadline.Token);
            using var buffer = new MemoryStream();
            var chunk = new byte[4096];
            int read;
            while ((read = await stream.ReadAsync(chunk.AsMemory(), deadline.Token)) != 0)
            {
                if (buffer.Length + read > 32768)
                    throw new CloudSyncTransportException("Connected operation challenge exceeds the supported size.", false);
                buffer.Write(chunk, 0, read);
            }
            using var challenge = JsonDocument.Parse(buffer.ToArray());
            cancellationToken.ThrowIfCancellationRequested();
            var proof = signChallenge(digest, challenge.RootElement.GetProperty("data"));
            request.Headers.Add("X-Darmaltoon-Operation-Challenge", proof.Token);
            request.Headers.Add("X-Darmaltoon-Operation-Signature", proof.Signature);
            request.Content = new ByteArrayContent(body);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        }
        else
        {
            request.Content = JsonContent.Create(new PushRequest(payloadEvents), options: JsonOptions);
        }

        using var response = await SendAsync(request, cancellationToken);
        if (revision is not null)
        {
            return await ReadBranchPushResponseAsync(response.Content, payloadEvents, scopedAdjustments, cancellationToken);
        }

        var envelope = await response.Content.ReadFromJsonAsync<PushEnvelope>(
            JsonOptions,
            cancellationToken)
            ?? throw new CloudSyncTransportException(
                "The Darmaltoon cloud sync server returned an empty push response.",
                retryable: true);

        return envelope.Data.Results.Select(ToPushAcknowledgement).ToList();
    }

    private const int MaxBranchPushResponseBytes = 256 * 1024;

    private async Task<IReadOnlyList<CloudSyncPushAcknowledgement>> ReadBranchPushResponseAsync(
        HttpContent content, IReadOnlyList<PushEvent> sent, IReadOnlyDictionary<string, string> scopedAdjustments,
        CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength > MaxBranchPushResponseBytes) throw BranchPushBodyTooLarge();

        // The HttpClient timeout only covers headers in ResponseHeadersRead mode.
        // Bound the actual decoded body as well as the declared length.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(_options.TimeoutSeconds));
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(MaxBranchPushResponseBytes + 1);
        try
        {
            await using var stream = await content.ReadAsStreamAsync(deadline.Token);
            var count = 0;
            while (true)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(count, MaxBranchPushResponseBytes + 1 - count), deadline.Token);
                if (read == 0) break;
                count += read;
                if (count > MaxBranchPushResponseBytes) throw BranchPushBodyTooLarge();
            }

            deadline.Token.ThrowIfCancellationRequested();
            using var document = JsonDocument.Parse(buffer.AsMemory(0, count));
            return ReadBranchPushResults(document.RootElement, sent, scopedAdjustments);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new CloudSyncTransportException("Darmaltoon branch acknowledgement body timed out.", true, ex);
        }
        catch (JsonException ex)
        {
            throw new CloudSyncTransportException("Darmaltoon returned an invalid branch acknowledgement.", false, ex);
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    private static CloudSyncTransportException BranchPushBodyTooLarge() =>
        new("Darmaltoon branch acknowledgement exceeds the response size limit.", false);

    private static IReadOnlyList<CloudSyncPushAcknowledgement> ReadBranchPushResults(
        JsonElement envelope, IReadOnlyList<PushEvent> sent, IReadOnlyDictionary<string, string> scopedAdjustments)
    {
        RequireUniqueFields(envelope);
        if (!envelope.TryGetProperty("data", out var data)) throw InvalidPushResponse();
        RequireUniqueFields(data);
        if (!data.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
            throw InvalidPushResponse();

        var parsed = new List<CloudSyncPushAcknowledgement>();
        var remaining = sent.Select(item => item.IdempotencyKey).ToHashSet(StringComparer.Ordinal);
        foreach (var row in results.EnumerateArray())
        {
            RequireUniqueFields(row);
            var response = row.Deserialize<PushResult>(JsonOptions) ?? throw InvalidPushResponse();
            var properties = row.EnumerateObject().Select(property => property.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var hasReceiptFields = properties.Contains("acceptance_id") || properties.Contains("acceptance_receipt");
            if (scopedAdjustments.Count > 0 && !remaining.Remove(ReadIdentity(row, "idempotency_key", 191)))
                throw InvalidPushResponse();
            var acknowledgement = ToPushAcknowledgement(response);
            if (scopedAdjustments.Count > 0 && scopedAdjustments.TryGetValue(response.IdempotencyKey, out var localId))
            {
                var status = ReadIdentity(row, "status", 32);
                if (status == "accepted")
                {
                    if (response.Retryable || response.RequiresReconciliation ||
                        ReadIdentity(row, "local_id", 128) != localId ||
                        ReadIdentity(row, "aggregate_type", 64) != "inventory_adjustment")
                        throw InvalidPushResponse();
                    var serverId = ReadIdentity(row, "server_id", 128);
                    acknowledgement = acknowledgement with
                    {
                        BranchAdjustmentReceipt = new CloudSyncBranchAdjustmentReceipt(localId, serverId,
                            response.IdempotencyKey, ReadIdentity(row, "acceptance_id", 128),
                            ReadIdentity(row, "acceptance_receipt", 8192)),
                    };
                }
                else if (hasReceiptFields || string.Equals(status, "accepted", StringComparison.OrdinalIgnoreCase))
                    throw InvalidPushResponse();
            }
            else if (hasReceiptFields)
                throw InvalidPushResponse();

            parsed.Add(acknowledgement);
        }

        if (scopedAdjustments.Count > 0 && remaining.Count != 0) throw InvalidPushResponse();
        return parsed;
    }

    private static bool IsBranchAdjustment(string eventType, JsonElement payload) =>
        eventType == "inventory.adjusted" && payload.ValueKind == JsonValueKind.Object &&
        payload.EnumerateObject().Any(field => field.NameEquals("branch_id") || field.NameEquals("server_product_batch_id") ||
            (field.NameEquals("protocol") && field.Value.ValueKind == JsonValueKind.String &&
                field.Value.GetString() == "branch_inventory_adjustment_v1"));

    private static void RequireUniqueFields(JsonElement node)
    {
        if (node.ValueKind != JsonValueKind.Object) throw InvalidPushResponse();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (node.EnumerateObject().Any(field => !names.Add(field.Name))) throw InvalidPushResponse();
    }

    private static string ReadIdentity(JsonElement node, string key, int maxLength)
    {
        if (node.TryGetProperty(key, out var field) && field.ValueKind == JsonValueKind.String &&
            field.GetString() is { Length: > 0 } value && value.Length <= maxLength &&
            value.All(c => !char.IsWhiteSpace(c) && !char.IsControl(c)))
            return value;
        throw InvalidPushResponse();
    }

    private static CloudSyncTransportException InvalidPushResponse() =>
        new("Darmaltoon branch inventory adjustment acknowledgement is incomplete or ambiguous.", false);

    private static CloudSyncPushAcknowledgement ToPushAcknowledgement(PushResult x) =>
        new(x.IdempotencyKey, x.Status, x.Code, x.Message, x.Retryable, x.ServerId, x.ServerUpdatedAt)
        { RequiresReconciliation = x.RequiresReconciliation };

    internal Task<JsonElement> ReadConnectedScopeAsync(string token, CancellationToken cancellationToken) =>
        ReadConnectedDataAsync(token, "/api/v2/desktop/access/branch-scope", null, cancellationToken);

    internal Task<JsonElement> ReadConnectedDashboardAsync(string token, BranchSyncScope scope, CancellationToken ct) =>
        ReadConnectedDataAsync(token, "/api/v2/desktop/dashboard?branch_id=" + Uri.EscapeDataString(scope.BranchId), scope.Revision, ct);

    internal Task<JsonElement> ReadConnectedPosCatalogAsync(string token, BranchSyncScope scope, string location, string search, CancellationToken ct) =>
        ReadConnectedDataAsync(token, "/api/v2/desktop/pos/catalog?branch_id=" + Uri.EscapeDataString(scope.BranchId) +
            "&stock_location_id=" + Uri.EscapeDataString(location) + "&q=" + Uri.EscapeDataString(search), scope.Revision, ct);

    internal Task<JsonElement> ReadConnectedPosReceiptAsync(string token, BranchSyncScope scope, string location, string sale, string key, CancellationToken ct) =>
        ReadConnectedDataAsync(token, "/api/v2/desktop/pos/receipt?branch_id=" + Uri.EscapeDataString(scope.BranchId) +
            "&stock_location_id=" + Uri.EscapeDataString(location) + "&sale_id=" + Uri.EscapeDataString(sale) +
            "&idempotency_key=" + Uri.EscapeDataString(key), scope.Revision, ct);

    internal Task<JsonElement> ReadConnectedPosCustomersAsync(string token, BranchSyncScope scope, string location, string search, CancellationToken ct) =>
        ReadConnectedDataAsync(token, "/api/v2/desktop/pos/customers?branch_id=" + Uri.EscapeDataString(scope.BranchId) +
            "&stock_location_id=" + Uri.EscapeDataString(location) + "&q=" + Uri.EscapeDataString(search), scope.Revision, ct);

    internal Task<JsonElement> ReadSaleReturnSourceAsync(string token, BranchSyncScope scope, string location, string number, CancellationToken ct) =>
        ReadConnectedDataAsync(token, "/api/v2/desktop/sales/returns/sources?branch_id=" + Uri.EscapeDataString(scope.BranchId) +
            "&stock_location_id=" + Uri.EscapeDataString(location) + "&sale_number=" + Uri.EscapeDataString(number), scope.Revision, ct);

    internal Task<JsonElement> ReadSaleReturnQuoteAsync(string token, BranchSyncScope scope, string location, ConnectedSaleReturnSource source,
        IReadOnlyList<(string LineId, decimal Quantity)> lines, CancellationToken ct) =>
        ReadConnectedDataAsync(token, "/api/v2/desktop/sales/returns/quote", scope.Revision, ct, new
        {
            branch_id = scope.BranchId, stock_location_id = location, sale_id = source.SaleId,
            lines = lines.Select(x => new { sale_line_id = x.LineId, quantity = x.Quantity.ToString("0.0000", System.Globalization.CultureInfo.InvariantCulture) }).ToArray()
        });

    internal Task<JsonElement> ReadAdministrationAsync(string token, BranchSyncScope scope, string location, CancellationToken ct) =>
        ReadConnectedDataAsync(token, "/api/v2/desktop/administration/workspace?branch_id=" + Uri.EscapeDataString(scope.BranchId) +
            "&stock_location_id=" + Uri.EscapeDataString(location), scope.Revision, ct);

    internal Task<JsonElement> ReadDetailedReportAsync(string token, BranchSyncScope scope, string location, string kind,
        DateOnly from, DateOnly to, string? after, CancellationToken ct) =>
        ReadConnectedDataAsync(token, "/api/v2/desktop/reports/details?branch_id=" + Uri.EscapeDataString(scope.BranchId) +
            "&stock_location_id=" + Uri.EscapeDataString(location) + "&kind=" + Uri.EscapeDataString(kind) +
            "&from=" + from.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) +
            "&to=" + to.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) +
            (after is null ? "" : "&after=" + Uri.EscapeDataString(after)), scope.Revision, ct);

    internal Task<JsonElement> ReadHistoricalFinanceAsync(string token, BranchSyncScope scope, string location, DateOnly from, DateOnly to, CancellationToken ct) =>
        ReadConnectedDataAsync(token, "/api/v2/desktop/finance/history?branch_id=" + Uri.EscapeDataString(scope.BranchId) +
            "&stock_location_id=" + Uri.EscapeDataString(location) + "&from=" + from.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) +
            "&to=" + to.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), scope.Revision, ct);

    internal Task<JsonElement> ReadFinanceAsync(string token, BranchSyncScope scope, string location, CancellationToken ct) =>
        ReadConnectedDataAsync(token, "/api/v2/desktop/finance/workspace?branch_id=" + Uri.EscapeDataString(scope.BranchId) +
            "&stock_location_id=" + Uri.EscapeDataString(location), scope.Revision, ct);

    internal Task<JsonElement> ReadTransfersAsync(string token, BranchSyncScope scope, string location, CancellationToken ct) =>
        ReadConnectedDataAsync(token, "/api/v2/desktop/transfers/workspace?branch_id=" + Uri.EscapeDataString(scope.BranchId) +
            "&stock_location_id=" + Uri.EscapeDataString(location), scope.Revision, ct);

    internal Task<JsonElement> ReadConnectedSettlementChoicesAsync(string token, BranchSyncScope scope, string location, string kind, string search, CancellationToken ct) =>
        ReadConnectedDataAsync(token, "/api/v2/desktop/settlements/choices?branch_id=" + Uri.EscapeDataString(scope.BranchId) +
            "&stock_location_id=" + Uri.EscapeDataString(location) + "&kind=" + Uri.EscapeDataString(kind) + "&q=" + Uri.EscapeDataString(search), scope.Revision, ct);

    internal Task<JsonElement> ReadConnectedPurchaseChoicesAsync(string token, BranchSyncScope scope, string location, string kind, string search, CancellationToken ct) =>
        ReadConnectedDataAsync(token, "/api/v2/desktop/purchases/choices?branch_id=" + Uri.EscapeDataString(scope.BranchId) +
            "&stock_location_id=" + Uri.EscapeDataString(location) + "&kind=" + Uri.EscapeDataString(kind) + "&q=" + Uri.EscapeDataString(search), scope.Revision, ct);

    internal Task<JsonElement> ReadConnectedStockWorkspaceAsync(string token, BranchSyncScope scope, string location, string search, CancellationToken ct) =>
        ReadConnectedDataAsync(token, "/api/v2/desktop/stock/workspace?branch_id=" + Uri.EscapeDataString(scope.BranchId) +
            "&stock_location_id=" + Uri.EscapeDataString(location) + "&q=" + Uri.EscapeDataString(search), scope.Revision, ct);

    internal Task<JsonElement> ReadPurchaseSourcesAsync(string token, BranchSyncScope scope, string location, string invoice, CancellationToken ct) =>
        ReadConnectedDataAsync(token, "/api/v2/desktop/purchases/return/sources?branch_id=" + Uri.EscapeDataString(scope.BranchId) +
            "&stock_location_id=" + Uri.EscapeDataString(location) + "&invoice_id=" + Uri.EscapeDataString(invoice), scope.Revision, ct);

    internal Task<JsonElement> PreviewPurchaseReturnAsync(string token, BranchSyncScope scope, string location, ConnectedPurchaseInvoice invoice,
        ConnectedReturnSource source, decimal quantity, bool refundable, CancellationToken ct) =>
        ReadConnectedDataAsync(token, "/api/v2/desktop/purchases/return/preview", scope.Revision, ct, new
        {
            branch_id = scope.BranchId, location_id = location, order_id = invoice.OrderId, invoice_id = invoice.Id, supplier_id = invoice.SupplierId,
            receipt_line_id = source.ReceiptLineId, batch_id = source.BatchId, quantity = quantity.ToString("0.0000", System.Globalization.CultureInfo.InvariantCulture),
            landed_cost_treatment = refundable ? "refundable" : "non_refundable",
        });

    internal Task<JsonElement> ReadConnectedCorrectionsAsync(string token, BranchSyncScope scope, string location, string? invoice, string? draft, CancellationToken ct) =>
        ReadConnectedDataAsync(token, "/api/v2/desktop/purchases/corrections?branch_id=" + Uri.EscapeDataString(scope.BranchId) +
            "&stock_location_id=" + Uri.EscapeDataString(location) + (invoice is null ? "" : "&invoice_id=" + Uri.EscapeDataString(invoice)) +
            (draft is null ? "" : "&draft_id=" + Uri.EscapeDataString(draft)), scope.Revision, ct);

    internal Task<JsonElement> SearchConnectedCorrectionMedicinesAsync(string token, BranchSyncScope scope, string location, string draft, string search, CancellationToken ct) =>
        ReadConnectedDataAsync(token, "/api/v2/desktop/purchases/corrections/medicines?branch_id=" + Uri.EscapeDataString(scope.BranchId) +
            "&stock_location_id=" + Uri.EscapeDataString(location) + "&draft_id=" + Uri.EscapeDataString(draft) +
            "&q=" + Uri.EscapeDataString(search), scope.Revision, ct);

    private async Task<JsonElement> ReadConnectedDataAsync(string token, string path, string? revision, CancellationToken cancellationToken, object? body = null)
    {
        using var request = CreateRequest(body is null ? HttpMethod.Get : HttpMethod.Post, path, token, revision);
        if (body is not null) request.Content = System.Net.Http.Json.JsonContent.Create(body);
        using var response = await SendAsync(request, cancellationToken);
        // Bound both time and size of the preview; it cannot establish offline authority.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(_options.TimeoutSeconds));
        using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
        using var bytes = new MemoryStream();
        var buffer = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(buffer.AsMemory(), deadline.Token)) != 0)
        {
            if (bytes.Length + read > 1024 * 1024)
                throw new CloudSyncTransportException("Connected branch scope exceeds the supported size.", false);
            bytes.Write(buffer, 0, read);
        }
        using var json = JsonDocument.Parse(bytes.ToArray());
        return json.RootElement.GetProperty("data").Clone();
    }

    public async Task<NativeDesktopScope> GetNativeScopeAsync(string token, CancellationToken cancellationToken = default)
    {
        using var request = CreateRequest(HttpMethod.Get, "/api/v1/desktop/access/branch-scope", token);
        using var response = await SendAsync(request, cancellationToken);
        using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken),
            cancellationToken: cancellationToken);
        return NativeDesktopScope.Parse(json.RootElement.GetProperty("data"));
    }

    public async Task<NativeReturnPreview> GetReturnPreviewAsync(string token, NativeDesktopScope scope,
        NativeReturnInput input, CancellationToken cancellationToken = default)
    {
        using var request = CreateRequest(HttpMethod.Post, "/api/v1/desktop/purchases/return-preview", token);
        request.Headers.Add("X-Darmaltoon-Branch-Scope", scope.Revision);
        request.Content = JsonContent.Create(input.ToPayload(scope.BusinessDate
            ?? throw new InvalidOperationException("Server business date is missing.")), options: JsonOptions);
        using var response = await SendAsync(request, cancellationToken);
        using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken),
            cancellationToken: cancellationToken);
        return NativeReturnPreview.Parse(scope, input, json.RootElement.GetProperty("data"));
    }

    public async Task<string> GetCsvTemplateAsync(string accessToken, string scopeRevision, string kind,
        string? locationId, CancellationToken cancellationToken = default)
    {
        NativeCsvCommand.ValidateScope(scopeRevision, kind, locationId);
        var path = "/api/v1/desktop/csv/template?kind=" + Uri.EscapeDataString(kind);
        if (locationId is not null) path += "&location_id=" + Uri.EscapeDataString(locationId);
        using var request = CreateRequest(HttpMethod.Get, path, accessToken);
        request.Headers.Add("X-Darmaltoon-Branch-Scope", scopeRevision);
        using var response = await SendAsync(request, cancellationToken);
        using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken),
            cancellationToken: cancellationToken);
        var data = json.RootElement.GetProperty("data");
        if (data.GetProperty("kind").GetString() != kind ||
            data.GetProperty("location_id").GetString() != locationId ||
            data.GetProperty("scope_revision").GetString() != scopeRevision)
            throw new CloudSyncTransportException("CSV template scope was not acknowledged.", true);
        var csv = data.GetProperty("csv").GetString();
        if (string.IsNullOrEmpty(csv) || System.Text.Encoding.UTF8.GetByteCount(csv) > 5 * 1024 * 1024)
            throw new CloudSyncTransportException("CSV template exceeds the supported size.", false);
        return csv;
    }

    public async Task<NativeCsvImportReceipt> ImportCsvAsync(string accessToken, NativeCsvCommand command,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        using var request = CreateRequest(HttpMethod.Post, "/api/v1/desktop/csv/import", accessToken);
        request.Headers.Add("X-Darmaltoon-Branch-Scope", command.ScopeRevision);
        using var document = JsonDocument.Parse(command.Event.PayloadJson);
        request.Content = JsonContent.Create(document.RootElement.Clone(), options: JsonOptions);
        using var response = await SendAsync(request, cancellationToken);
        using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken),
            cancellationToken: cancellationToken);
        var data = json.RootElement.GetProperty("data");
        var key = data.GetProperty("idempotency_key").GetString();
        if (key != command.Event.IdempotencyKey ||
            !data.GetProperty("created").TryGetInt32(out var created) || created < 0 ||
            !data.GetProperty("skipped").TryGetInt32(out var skipped) || skipped < 0)
            throw new CloudSyncTransportException("Unknown CSV outcome. Retain the original request.", true);
        return new NativeCsvImportReceipt(key, created, skipped);
    }

    // Read-only native purchasing stream. Never use an unscoped legacy pull
    // as a fallback, and never return a partial or cross-revision snapshot.
    public async Task<IReadOnlyList<JsonElement>> ReadNativePurchaseStreamAsync(string token,
        NativeDesktopScope scope, string stream, CancellationToken cancellationToken = default)
    {
        if (stream is not ("purchase_orders" or "purchase_invoices" or "goods_receipts" or "inventory" or "stock_locations" or "medicines"))
            throw new ArgumentException("Unsupported purchasing stream.", nameof(stream));
        if (!scope.ReturnEnabled && !scope.CorrectionEnabled)
            throw new InvalidOperationException("Native purchasing is not enabled.");
        var rows = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var seenCursors = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        for (var page = 0; page < 100; page++)
        {
            var path = $"{_options.PullPath.TrimEnd('/')}/{stream}?limit=250";
            if (cursor is not null) path += "&cursor=" + Uri.EscapeDataString(cursor);
            using var request = CreateRequest(HttpMethod.Get, path, token);
            request.Headers.Add("X-Darmaltoon-Branch-Scope", scope.Revision);
            using var response = await SendAsync(request, cancellationToken);
            using var document = await JsonDocument.ParseAsync(
                await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
            var data = document.RootElement.GetProperty("data");
            if (data.GetProperty("stream").GetString() != stream ||
                data.GetProperty("protocol").GetString() != "branch_sync_v1" ||
                data.GetProperty("scope_revision").GetString() != scope.Revision)
                throw new InvalidOperationException("Purchasing snapshot authority changed.");
            foreach (var row in data.GetProperty("data").EnumerateArray())
            {
                var id = row.GetProperty("id").GetString();
                if (string.IsNullOrWhiteSpace(id) || id.Length > 64 ||
                    (stream != "medicines" &&
                        !scope.Locations.Contains(stream == "stock_locations" ? id : row.GetProperty("stock_location_id").GetString() ?? "")))
                    throw new InvalidOperationException("Purchasing record is outside the current stock scope.");
                if (row.TryGetProperty("is_deleted", out var deleted) && deleted.ValueKind == JsonValueKind.True)
                    rows.Remove(id);
                else
                    rows[id] = row.Clone();
            }
            if (!data.GetProperty("has_more").GetBoolean()) return rows.Values.ToArray();
            cursor = data.GetProperty("next_cursor").GetString();
            if (string.IsNullOrWhiteSpace(cursor) || cursor.Length > 1000 || !seenCursors.Add(cursor))
                throw new InvalidOperationException("Invalid purchasing snapshot cursor.");
        }
        throw new InvalidOperationException("Purchasing snapshot exceeds the safe page limit; use the web application.");
    }

    public Task<CloudSyncPullPage> PullAsync(
        string accessToken, string stream, string? cursor, int limit, CancellationToken cancellationToken = default) =>
        PullCoreAsync(accessToken, stream, cursor, limit, null, cancellationToken);

    public Task<CloudSyncPullPage> PullBranchAsync(
        string accessToken, string revision, string stream, string? cursor, int limit, CancellationToken cancellationToken = default) =>
        PullCoreAsync(accessToken, stream, cursor, limit, BranchSyncScope.RequireRevision(revision), cancellationToken);

    private async Task<CloudSyncPullPage> PullCoreAsync(
        string accessToken, string stream, string? cursor, int limit, string? revision, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stream);
        limit = Math.Clamp(limit, 1, 250);

        var path = $"{_options.PullPath.TrimEnd('/')}/{Uri.EscapeDataString(stream)}?limit={limit}";
        if (!string.IsNullOrWhiteSpace(cursor))
            path += "&cursor=" + Uri.EscapeDataString(cursor);

        using var request = CreateRequest(
            HttpMethod.Get,
            path,
            accessToken, revision);

        using var response = await SendAsync(request, cancellationToken);
        var envelope = (revision is not null
            ? await ReadBoundedBranchPullAsync(response.Content, cancellationToken)
            : await response.Content.ReadFromJsonAsync<PullEnvelope>(JsonOptions, cancellationToken))
            ?? throw new CloudSyncTransportException(
                "The Darmaltoon cloud sync server returned an empty pull response.",
                retryable: true);

        if (!string.Equals(
                envelope.Data.Stream,
                stream,
                StringComparison.OrdinalIgnoreCase))
            throw new CloudSyncTransportException(
                "The Darmaltoon cloud sync server returned the wrong synchronization stream.",
                retryable: false);

        if (revision is not null && (envelope.Data.Protocol != "branch_sync_v1" || envelope.Data.ScopeRevision != revision))
            throw new CloudSyncAuthorizationException("The server did not confirm the requested branch scope.");

        var records = new List<CloudSyncRemoteRecord>(
            envelope.Data.Data.Count);

        foreach (var item in envelope.Data.Data)
        {
            if (!item.TryGetProperty("id", out var idElement))
                throw new CloudSyncTransportException(
                    $"Cloud sync stream '{stream}' returned a record without an id.",
                    retryable: false);

            var serverId = idElement.ValueKind switch
            {
                JsonValueKind.String => idElement.GetString(),
                JsonValueKind.Number => idElement.GetRawText(),
                _ => null,
            };

            if (string.IsNullOrWhiteSpace(serverId))
                throw new CloudSyncTransportException(
                    $"Cloud sync stream '{stream}' returned an invalid record id.",
                    retryable: false);

            DateTimeOffset? updatedAt = null;
            if (item.TryGetProperty("server_updated_at", out var updatedElement) &&
                updatedElement.ValueKind == JsonValueKind.String &&
                DateTimeOffset.TryParse(updatedElement.GetString(), out var parsed))
                updatedAt = parsed;

            records.Add(new CloudSyncRemoteRecord(
                serverId,
                item.GetRawText(),
                updatedAt));
        }

        return new CloudSyncPullPage(
            envelope.Data.Stream,
            records,
            envelope.Data.NextCursor,
            envelope.Data.HasMore,
            envelope.ServerTime);
    }

    private async Task<PullEnvelope?> ReadBoundedBranchPullAsync(HttpContent content, CancellationToken ct)
    {
        const int limit = 1024 * 1024;
        if (content.Headers.ContentLength > limit) throw TooLarge();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(_options.TimeoutSeconds));
        var bytes = System.Buffers.ArrayPool<byte>.Shared.Rent(limit + 1);
        try
        {
            await using var stream = await content.ReadAsStreamAsync(deadline.Token);
            var total = 0;
            while (true)
            {
                var read = await stream.ReadAsync(bytes.AsMemory(total, limit + 1 - total), deadline.Token);
                if (read == 0) break;
                total += read;
                if (total > limit) throw TooLarge();
            }
            deadline.Token.ThrowIfCancellationRequested();
            return JsonSerializer.Deserialize<PullEnvelope>(bytes.AsSpan(0, total), JsonOptions);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new CloudSyncTransportException("The scoped inventory response timed out.", true, ex);
        }
        catch (JsonException ex)
        {
            throw new CloudSyncTransportException("The scoped inventory response was invalid.", false, ex);
        }
        finally { System.Buffers.ArrayPool<byte>.Shared.Return(bytes, clearArray: true); }

        static CloudSyncTransportException TooLarge() =>
            new("The scoped inventory response exceeded its size limit.", false);
    }

    // Authenticated server identity only. This does not establish local batch lineage.
    public async Task<BranchServerBatchIdentity> ReadBranchBatchIdentityAsync(
        string accessToken, BranchSyncScope scope, string locationId, string batchId,
        CancellationToken cancellationToken = default)
    {
        if (!ExactUlid(scope.BranchId) || !ExactUlid(locationId) || !ExactUlid(batchId) ||
            !scope.IncludesLocation(locationId))
            throw new CloudSyncAuthorizationException("The requested batch is outside the exact branch scope.");

        var path = $"api/v1/desktop/branches/{scope.BranchId}/locations/{locationId}/inventory-batches/{batchId}/identity";
        using var request = CreateRequest(HttpMethod.Get, path, accessToken, scope.Revision);
        using var response = await SendAsync(request, cancellationToken);
        const int limit = 4096;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(_options.TimeoutSeconds));
        if (response.Content.Headers.ContentLength > limit)
            throw new CloudSyncTransportException("The batch identity response exceeded its size limit.", false);
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
            var bytes = new byte[limit + 1];
            var total = 0;
            while (true)
            {
                var read = await stream.ReadAsync(bytes.AsMemory(total), deadline.Token);
                if (read == 0) break;
                total += read;
                if (total > limit)
                    throw new CloudSyncTransportException("The batch identity response exceeded its size limit.", false);
            }

            deadline.Token.ThrowIfCancellationRequested();
            using var json = JsonDocument.Parse(bytes.AsMemory(0, total), new JsonDocumentOptions { MaxDepth = 3 });
            var outer = json.RootElement;
            if (outer.ValueKind != JsonValueKind.Object || outer.EnumerateObject().Count() != 1 ||
                !outer.TryGetProperty("data", out var row) || row.ValueKind != JsonValueKind.Object)
                throw InvalidBatchIdentity();
            var fields = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var pair in row.EnumerateObject())
                if (pair.Value.ValueKind != JsonValueKind.String || !fields.TryAdd(pair.Name, pair.Value.GetString()!))
                    throw InvalidBatchIdentity();

            if (fields.Count != 5 || fields.GetValueOrDefault("protocol") != "desktop_branch_batch_identity_v1" ||
                fields.GetValueOrDefault("scope_revision") != scope.Revision ||
                fields.GetValueOrDefault("branch_id") != scope.BranchId ||
                fields.GetValueOrDefault("stock_location_id") != locationId || fields.GetValueOrDefault("id") != batchId)
                throw InvalidBatchIdentity();
            return new(scope.Revision, scope.BranchId, locationId, batchId);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new CloudSyncTransportException("The batch identity response timed out.", true, ex);
        }
        catch (JsonException)
        {
            throw InvalidBatchIdentity();
        }
    }

    private static bool ExactUlid(string value) => value is { Length: 26 } && value[0] is >= '0' and <= '7' &&
        (value == value.ToUpperInvariant() || value == value.ToLowerInvariant()) &&
        value.All(c => "0123456789ABCDEFGHJKMNPQRSTVWXYZ".Contains(char.ToUpperInvariant(c)));

    private static CloudSyncAuthorizationException InvalidBatchIdentity() =>
        new("The server did not confirm the exact scoped batch identity.");

    private HttpRequestMessage CreateRequest(
        HttpMethod method,
        string path,
        string accessToken,
        string? revision = null)
    {
        if (string.IsNullOrWhiteSpace(accessToken))
            throw new CloudSyncAuthorizationException(
                "A protected desktop access token is required for cloud synchronization.");

        var request = new HttpRequestMessage(method, path);
        request.Headers.Accept.Add(
            new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Authorization =
            new AuthenticationHeaderValue("Bearer", accessToken);
        if (revision is not null)
            request.Headers.Add("X-Darmaltoon-Branch-Scope", revision);
        return request;
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        try
        {
            var response = await _httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);

            if (response.StatusCode is HttpStatusCode.Unauthorized or
                HttpStatusCode.Forbidden)
            {
                var message = await ReadErrorAsync(response, cancellationToken);
                response.Dispose();
                throw new CloudSyncAuthorizationException(
                    message ?? "The BusinessOS desktop synchronization session is no longer authorized.");
            }

            if (!response.IsSuccessStatusCode)
            {
                var message = await ReadErrorAsync(response, cancellationToken);
                var retryable =
                    response.StatusCode == HttpStatusCode.RequestTimeout ||
                    (int)response.StatusCode == 429 ||
                    (int)response.StatusCode >= 500;
                var statusCode = (int)response.StatusCode;
                response.Dispose();
                throw new CloudSyncTransportException(
                    message ??
                    $"Darmaltoon cloud synchronization failed with HTTP {statusCode}.",
                    retryable);
            }

            return response;
        }
        catch (CloudSyncAuthorizationException)
        {
            throw;
        }
        catch (CloudSyncTransportException)
        {
            throw;
        }
        catch (OperationCanceledException exception)
            when (!cancellationToken.IsCancellationRequested)
        {
            throw new CloudSyncTransportException(
                "Darmaltoon cloud synchronization timed out.",
                retryable: true,
                exception);
        }
        catch (HttpRequestException exception)
        {
            throw new CloudSyncTransportException(
                "Darmaltoon cloud synchronization is temporarily unreachable.",
                retryable: true,
                exception);
        }
    }

    private static async Task<string?> ReadErrorAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        try
        {
            using var document = JsonDocument.Parse(
                await response.Content.ReadAsStringAsync(cancellationToken));

            if (document.RootElement.TryGetProperty(
                    "message",
                    out var message) &&
                message.ValueKind == JsonValueKind.String)
                return message.GetString();
        }
        catch (JsonException)
        {
        }

        return null;
    }

    public void Dispose()
    {
        if (_ownsClient)
            _httpClient.Dispose();
    }

    private sealed record PolicyEnvelope(
        [property: JsonPropertyName("data")]
        PolicyData Data,
        [property: JsonPropertyName("server_time")]
        DateTimeOffset ServerTime);

    private sealed record PolicyData(
        [property: JsonPropertyName("enabled")]
        bool Enabled,
        [property: JsonPropertyName("managed_by")]
        string ManagedBy,
        [property: JsonPropertyName("message")]
        string Message);

    private sealed record PushRequest(
        [property: JsonPropertyName("events")]
        IReadOnlyList<PushEvent> Events);

    private sealed record PushEvent(
        [property: JsonPropertyName("idempotency_key")]
        string IdempotencyKey,
        [property: JsonPropertyName("event_type")]
        string EventType,
        [property: JsonPropertyName("payload")]
        JsonElement Payload);

    private sealed record PushEnvelope(
        [property: JsonPropertyName("data")]
        PushData Data,
        [property: JsonPropertyName("server_time")]
        DateTimeOffset ServerTime);

    private sealed record PushData(
        [property: JsonPropertyName("results")]
        IReadOnlyList<PushResult> Results);

    private sealed record PushResult(
        [property: JsonPropertyName("idempotency_key")]
        string IdempotencyKey,
        [property: JsonPropertyName("status")]
        string Status,
        [property: JsonPropertyName("code")]
        string? Code,
        [property: JsonPropertyName("message")]
        string? Message,
        [property: JsonPropertyName("retryable")]
        bool Retryable,
        [property: JsonPropertyName("server_id")]
        string? ServerId,
        [property: JsonPropertyName("server_updated_at")]
        DateTimeOffset? ServerUpdatedAt,
        [property: JsonPropertyName("requires_reconciliation")]
        bool RequiresReconciliation);

    private sealed record PullEnvelope(
        [property: JsonPropertyName("data")]
        PullData Data,
        [property: JsonPropertyName("server_time")]
        DateTimeOffset ServerTime);

    private sealed record PullData(
        [property: JsonPropertyName("stream")]
        string Stream,
        [property: JsonPropertyName("data")]
        IReadOnlyList<JsonElement> Data,
        [property: JsonPropertyName("next_cursor")]
        string? NextCursor,
        [property: JsonPropertyName("has_more")]
        bool HasMore,
        [property: JsonPropertyName("scope_revision")]
        string? ScopeRevision,
        [property: JsonPropertyName("protocol")]
        string? Protocol);
}
