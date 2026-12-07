using System.Text.Json;
using System.Text;
using BusinessOS.Pharmacy.Application.Abstractions.Sync;

namespace BusinessOS.Pharmacy.Sync;

public sealed record BranchBatchApprovalExpectation(BranchSyncScope Scope, Guid DatabaseInstanceId,
    string DeviceId, string StockLocationId, string ServerBatchId);
public sealed record BranchBatchApprovalEnvelope(string SourceRecord, string ApprovalToken)
{
    public override string ToString() => "[Signed branch batch approval]";
}
public sealed record BranchBatchApprovalProposal(string RequestKey, string LocalBatchId, string LocalMedicineId,
    string ServerMedicineId, string RemotePayloadJson, string BatchContentJson, string? CursorBefore);

public interface IBranchBatchApprovalTransport
{
    Task<BranchBatchApprovalEnvelope> ReadBatchApprovalAsync(string accessToken,
        BranchBatchApprovalExpectation expected, string sourceRecord, CancellationToken ct = default);
    Task<BranchBatchApprovalEnvelope> ApproveBatchImportAsync(string accessToken,
        BranchBatchApprovalExpectation expected, BranchBatchApprovalProposal proposal, CancellationToken ct = default);
    Task RevokeBatchImportApprovalAsync(string accessToken, BranchSyncScope scope, string sourceRecord, CancellationToken ct = default);
}

public sealed partial class CloudSyncClient
{
    public Task<BranchBatchApprovalEnvelope> ReadBatchApprovalAsync(string accessToken,
        BranchBatchApprovalExpectation expected, string sourceRecord, CancellationToken ct = default)
    {
        if (!ExactUlid(sourceRecord)) throw ApprovalDenied();
        return BatchApprovalAsync(accessToken, expected, sourceRecord, null, ct);
    }

    // Explicit administrator action. Neither the import loop nor retries create approvals.
    public Task<BranchBatchApprovalEnvelope> ApproveBatchImportAsync(string accessToken,
        BranchBatchApprovalExpectation expected, BranchBatchApprovalProposal proposal, CancellationToken ct = default) =>
        BatchApprovalAsync(accessToken, expected, null, proposal, ct);

    public async Task RevokeBatchImportApprovalAsync(string accessToken, BranchSyncScope scope, string sourceRecord,
        CancellationToken ct = default)
    {
        if (!ExactUlid(scope.BranchId) || !ExactUlid(sourceRecord)) throw ApprovalDenied();
        using var request = CreateRequest(HttpMethod.Post,
            $"api/v1/desktop/branches/{scope.BranchId}/batch-import-approvals/{sourceRecord}/revoke", accessToken, scope.Revision);
        using var response = await SendAsync(request, ct).ConfigureAwait(false);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(_options.TimeoutSeconds));
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
            var bytes = new byte[1025];
            var total = 0;
            while (true)
            {
                var count = await stream.ReadAsync(bytes.AsMemory(total), deadline.Token).ConfigureAwait(false);
                if (count == 0) break;
                total += count;
                if (total > 1024) throw ApprovalDenied();
            }
            using var document = JsonDocument.Parse(bytes.AsMemory(0, total));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 1 ||
                !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object || data.EnumerateObject().Count() != 2 ||
                !data.TryGetProperty("source_record", out var id) || id.ValueKind != JsonValueKind.String || id.GetString() != sourceRecord ||
                !data.TryGetProperty("revoked", out var revoked) || revoked.ValueKind != JsonValueKind.True) throw ApprovalDenied();
        }
        catch (JsonException) { throw ApprovalDenied(); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { throw new CloudSyncTransportException("The approval revocation response timed out. Retry the same source record.", true); }
    }

    private async Task<BranchBatchApprovalEnvelope> BatchApprovalAsync(string accessToken,
        BranchBatchApprovalExpectation expected, string? sourceRecord, BranchBatchApprovalProposal? proposal, CancellationToken ct)
    {
        var scope = expected.Scope;
        if (expected.DatabaseInstanceId == Guid.Empty || string.IsNullOrWhiteSpace(expected.DeviceId) ||
            !ExactUlid(scope.BranchId) || !ExactUlid(expected.StockLocationId) || !ExactUlid(expected.ServerBatchId) ||
            !scope.IncludesLocation(expected.StockLocationId)) throw ApprovalDenied();
        var path = $"api/v1/desktop/branches/{scope.BranchId}/batch-import-approvals" +
            (sourceRecord is null ? "" : "/" + sourceRecord);
        using var request = CreateRequest(proposal is null ? HttpMethod.Get : HttpMethod.Post, path, accessToken, scope.Revision);
        if (proposal is not null)
        {
            if (!Guid.TryParseExact(proposal.RequestKey, "D", out var key) || key == Guid.Empty ||
                proposal.LocalBatchId is not { Length: > 0 and <= 36 } || proposal.LocalMedicineId is not { Length: > 0 and <= 36 } ||
                !ExactUlid(proposal.ServerMedicineId) || proposal.RemotePayloadJson is not { Length: > 0 and <= 8192 } ||
                proposal.BatchContentJson is not { Length: > 0 and <= 8192 } || proposal.CursorBefore?.Length > 1000)
                throw ApprovalDenied();
            request.Content = new StringContent(JsonSerializer.Serialize(new
            {
                confirmation = "approve_exact_batch_mapping", request_key = proposal.RequestKey,
                database_instance_id = expected.DatabaseInstanceId.ToString("D"),
                local_batch_id = proposal.LocalBatchId, local_medicine_id = proposal.LocalMedicineId,
                server_batch_id = expected.ServerBatchId, server_medicine_id = proposal.ServerMedicineId,
                stock_location_id = expected.StockLocationId, remote_payload_json = proposal.RemotePayloadJson,
                batch_content_json = proposal.BatchContentJson, cursor_before = proposal.CursorBefore,
            }), Encoding.UTF8, "application/json");
        }
        using var response = await SendAsync(request, ct).ConfigureAwait(false);
        const int limit = 32768;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(_options.TimeoutSeconds));
        if (response.Content.Headers.ContentLength > limit) throw ApprovalDenied();
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
            var bytes = new byte[limit + 1];
            var total = 0;
            while (true)
            {
                var count = await stream.ReadAsync(bytes.AsMemory(total), deadline.Token).ConfigureAwait(false);
                if (count == 0) break;
                total += count;
                if (total > limit) throw ApprovalDenied();
            }
            using var json = JsonDocument.Parse(bytes.AsMemory(0, total), new JsonDocumentOptions { MaxDepth = 3 });
            if (json.RootElement.ValueKind != JsonValueKind.Object || json.RootElement.EnumerateObject().Count() != 1 ||
                !json.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object) throw ApprovalDenied();
            var fields = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var field in data.EnumerateObject())
                if (field.Value.ValueKind != JsonValueKind.String || !fields.TryAdd(field.Name, field.Value.GetString()!)) throw ApprovalDenied();
            if (fields.Count != 12 || fields.GetValueOrDefault("protocol") != "desktop_batch_approval_response_v1" ||
                fields.GetValueOrDefault("tenant_id") != scope.TenantId || fields.GetValueOrDefault("user_id") != scope.UserId ||
                fields.GetValueOrDefault("activation_id") != scope.ActivationId || fields.GetValueOrDefault("device_id") != expected.DeviceId ||
                fields.GetValueOrDefault("database_instance_id") != expected.DatabaseInstanceId.ToString("D") ||
                fields.GetValueOrDefault("branch_id") != scope.BranchId || fields.GetValueOrDefault("scope_revision") != scope.Revision ||
                fields.GetValueOrDefault("stock_location_id") != expected.StockLocationId ||
                fields.GetValueOrDefault("server_batch_id") != expected.ServerBatchId ||
                !fields.TryGetValue("source_record", out var id) || !ExactUlid(id) || (sourceRecord is not null && id != sourceRecord) ||
                !fields.TryGetValue("approval_token", out var token) || token is not { Length: > 0 and <= 24000 }) throw ApprovalDenied();
            // The durable store independently verifies the token signature and approved facts.
            return new(id, token);
        }
        catch (JsonException) { throw ApprovalDenied(); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { throw new CloudSyncTransportException("The current batch approval request timed out.", true); }
    }

    private static CloudSyncAuthorizationException ApprovalDenied() =>
        new("The server did not confirm the exact current batch approval.");
}
