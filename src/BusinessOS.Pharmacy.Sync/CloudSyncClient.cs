using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Authentication;
using System.Text.Json;
using System.Text.Json.Serialization;
using BusinessOS.Pharmacy.Application.Abstractions.Sync;

namespace BusinessOS.Pharmacy.Sync;

public sealed class CloudSyncClient : ICloudSyncTransport, IDisposable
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
        string accessToken,
        IReadOnlyList<CloudSyncOutboxItem> events,
        CancellationToken cancellationToken = default) =>
        PushCoreAsync(accessToken, events, null, cancellationToken);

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

    private async Task<IReadOnlyList<CloudSyncPushAcknowledgement>> PushCoreAsync(
        string accessToken, IReadOnlyList<CloudSyncOutboxItem> events,
        string? purchaseScopeRevision, CancellationToken cancellationToken)
    {
        if (events.Any(x => x.EventType is "purchase.return.v1" or "purchase.correction.v1" or "purchase.correction.complete.v1") &&
            (purchaseScopeRevision is null || events.Count != 1))
            throw new CloudSyncTransportException("Purchase command requires an explicit current branch scope.", true);
        if (events.Count == 0)
            return [];

        var payloadEvents = new List<PushEvent>(events.Count);
        foreach (var item in events)
        {
            using var document = JsonDocument.Parse(item.PayloadJson);
            payloadEvents.Add(new PushEvent(
                item.IdempotencyKey,
                item.EventType == "sale.completed" &&
                    document.RootElement.ValueKind == JsonValueKind.Object &&
                    document.RootElement.TryGetProperty("walk_in_adjustment_v1", out _)
                        ? "sale.walk_in_adjusted.v1"
                        : item.EventType,
                document.RootElement.Clone()));
        }

        using var request = CreateRequest(
            HttpMethod.Post,
            _options.PushPath,
            accessToken);
        if (purchaseScopeRevision is not null)
            request.Headers.Add("X-Darmaltoon-Branch-Scope", purchaseScopeRevision);
        request.Content = JsonContent.Create(
            new PushRequest(payloadEvents),
            options: JsonOptions);

        using var response = await SendAsync(request, cancellationToken);
        var envelope = await response.Content.ReadFromJsonAsync<PushEnvelope>(
            JsonOptions,
            cancellationToken)
            ?? throw new CloudSyncTransportException(
                "The Darmaltoon cloud sync server returned an empty push response.",
                retryable: true);

        return envelope.Data.Results
            .Select(x => new CloudSyncPushAcknowledgement(
                x.IdempotencyKey,
                x.Status,
                x.Code,
                x.Message,
                x.Retryable,
                x.ServerId,
                x.ServerUpdatedAt))
            .ToList();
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

    public async Task<CloudSyncPullPage> PullAsync(
        string accessToken,
        string stream,
        string? cursor,
        int limit,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stream);
        limit = Math.Clamp(limit, 1, 250);

        var path = $"{_options.PullPath.TrimEnd('/')}/{Uri.EscapeDataString(stream)}?limit={limit}";
        if (!string.IsNullOrWhiteSpace(cursor))
            path += "&cursor=" + Uri.EscapeDataString(cursor);

        using var request = CreateRequest(
            HttpMethod.Get,
            path,
            accessToken);

        using var response = await SendAsync(request, cancellationToken);
        var envelope = await response.Content.ReadFromJsonAsync<PullEnvelope>(
            JsonOptions,
            cancellationToken)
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

    private HttpRequestMessage CreateRequest(
        HttpMethod method,
        string path,
        string accessToken)
    {
        if (string.IsNullOrWhiteSpace(accessToken))
            throw new CloudSyncAuthorizationException(
                "A protected desktop access token is required for cloud synchronization.");

        var request = new HttpRequestMessage(method, path);
        request.Headers.Accept.Add(
            new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Authorization =
            new AuthenticationHeaderValue("Bearer", accessToken);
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
        DateTimeOffset? ServerUpdatedAt);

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
        bool HasMore);
}
