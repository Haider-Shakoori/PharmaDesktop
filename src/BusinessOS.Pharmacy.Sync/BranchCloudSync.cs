using System.Security.Cryptography;
using System.Text.Json;
using BusinessOS.Pharmacy.Application.Abstractions.Sync;

namespace BusinessOS.Pharmacy.Sync;

/// <summary>One fresh authenticated selection, not a source of permission in itself.</summary>
public sealed class BranchSyncScope
{
    private readonly HashSet<string> _locations;

    public BranchSyncScope(string tenantId, string userId, string activationId, string branchId,
        string revision, IEnumerable<string> locationIds, bool canPostSales)
    {
        TenantId = RequireId(tenantId);
        UserId = RequireId(userId);
        ActivationId = RequireId(activationId);
        BranchId = RequireId(branchId);
        Revision = RequireRevision(revision);
        _locations = locationIds.Select(RequireId).ToHashSet(StringComparer.Ordinal);
        CanPostSales = canPostSales;
        ScopeKey = "branch-sync-v1:" + Convert.ToHexStringLower(SHA256.HashData(
            JsonSerializer.SerializeToUtf8Bytes(new[] { TenantId, UserId, ActivationId, BranchId, Revision })));
    }

    public string TenantId { get; }
    public string UserId { get; }
    public string ActivationId { get; }
    public string BranchId { get; }
    public string Revision { get; }
    public bool CanPostSales { get; }
    public string ScopeKey { get; }

    public bool IncludesLocation(string id) => _locations.Contains(id);

    public bool Matches(BranchSyncScope current) => ScopeKey == current.ScopeKey &&
        CanPostSales == current.CanPostSales && _locations.SetEquals(current._locations);

    internal static string RequireRevision(string revision) =>
        revision is { Length: 64 } && revision.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'))
            ? revision : throw new CloudSyncAuthorizationException("A verified branch scope revision is required.");

    private static string RequireId(string id) =>
        !string.IsNullOrWhiteSpace(id) && id.Length <= 128 && id.All(c => !char.IsControl(c))
            ? id : throw new CloudSyncAuthorizationException("The branch scope identity is incomplete.");
}

public interface IBranchCloudSyncTransport
{
    Task<CloudSyncPullPage> PullBranchAsync(string accessToken, string revision, string stream,
        string? cursor, int limit, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<CloudSyncPushAcknowledgement>> PushBranchAsync(string accessToken, string revision,
        IReadOnlyList<CloudSyncOutboxItem> events, CancellationToken cancellationToken = default);
}

/// <summary>
/// Intentionally separate from the existing tenant-wide store. An implementation must
/// reject a stale active scope and expected checkpoint atomically with branch-aware writes.
/// Acknowledgements use the original tenant/actor, outbox ID and idempotency key.
/// Unknown-owner or unsupported events must remain durable and untouched.
/// </summary>
public interface IBranchCloudSyncStore
{
    Task<string?> ReadCheckpointAsync(BranchSyncScope scope, string stream, CancellationToken cancellationToken);
    Task ApplyPageAsync(BranchSyncScope scope, string stream, string? expectedCursor, string? nextCursor,
        IReadOnlyList<CloudSyncRemoteRecord> records, CancellationToken cancellationToken);
    Task AcceptOriginalAsync(BranchSyncScope scope, CloudSyncOutboxItem original,
        CloudSyncPushAcknowledgement acknowledgement, CancellationToken cancellationToken);
}

/// <summary>Opt-in coordinator; never routes a scoped run to the legacy transport or store.</summary>
public sealed class BranchCloudSync(
    IBranchCloudSyncTransport transport, IBranchCloudSyncStore store,
    Func<CancellationToken, Task<BranchSyncScope?>> readCurrentScope)
{
    public async Task<CloudSyncPullPage> PullPageAsync(
        BranchSyncScope scope, string accessToken, string stream, int take, CancellationToken ct = default)
    {
        if (stream is not ("branches" or "stock_locations" or "inventory" or "sales" or "expenses" or "inventory_adjustments"
            or "cashier_shifts" or "daily_closings" or "medicines" or "customers" or "suppliers"))
            throw new CloudSyncAuthorizationException("This stream does not have a desktop branch materialization rule.");

        var cursor = await store.ReadCheckpointAsync(scope, stream, ct);
        await RequireCurrentAsync(scope, ct);
        var boundedTake = Math.Clamp(take, 1, 250);
        var page = await transport.PullBranchAsync(accessToken, scope.Revision, stream, cursor, boundedTake, ct);
        if (page.Stream != stream || page.Records.Count > boundedTake || page.NextCursor is { Length: > 1000 } ||
            (page.HasMore && (string.IsNullOrWhiteSpace(page.NextCursor) || page.NextCursor == cursor)) ||
            (cursor is not null && page.NextCursor is null))
            throw new CloudSyncTransportException("The branch synchronization page cannot be checkpointed.", retryable: false);

        var retained = page.Records.Where(r => Includes(scope, stream, r)).ToArray();
        // Store implementation must verify live local scope again inside its commit lock.
        await RequireCurrentAsync(scope, ct);
        await store.ApplyPageAsync(scope, stream, cursor, page.NextCursor, retained, ct);
        return page with { Records = retained };
    }

    public async Task<int> PushOriginalSalesAsync(BranchSyncScope scope, string token,
        IReadOnlyList<CloudSyncOutboxItem> candidates, CancellationToken ct = default)
    {
        await RequireCurrentAsync(scope, ct);
        if (!scope.CanPostSales) return 0;
        var batch = candidates.Where(item => IsAuthorizedOriginalSale(scope, item))
            .GroupBy(item => item.IdempotencyKey, StringComparer.Ordinal)
            .Where(group => group.Count() == 1).Select(group => group.Single()).Take(25).ToArray();
        if (batch.Length == 0) return 0;

        var acknowledgements = await transport.PushBranchAsync(token, scope.Revision, batch, ct);
        await RequireCurrentAsync(scope, ct);
        var index = acknowledgements.ToLookup(item => item.IdempotencyKey, StringComparer.Ordinal);
        var accepted = 0;
        foreach (var original in batch)
        {
            var match = index[original.IdempotencyKey];
            if (match.Count() != 1) continue;
            var ack = match.Single();
            if (ack.RequiresReconciliation || ack.Status != "accepted") continue;
            await RequireCurrentAsync(scope, ct);
            await store.AcceptOriginalAsync(scope, original, ack, ct);
            accepted++;
        }
        return accepted;
    }

    private async Task RequireCurrentAsync(BranchSyncScope expected, CancellationToken ct)
    {
        var current = await readCurrentScope(ct);
        if (current is null || !expected.Matches(current))
            throw new CloudSyncAuthorizationException("Branch access changed; pending transactions were retained.");
    }

    private static bool IsAuthorizedOriginalSale(BranchSyncScope scope, CloudSyncOutboxItem item)
    {
        if (item.EventType != "sale.completed" || item.TenantId != scope.TenantId || item.ActorUserId != scope.UserId ||
            string.IsNullOrWhiteSpace(item.IdempotencyKey) || item.IdempotencyKey.Length > 191) return false;
        try
        {
            using var parsed = JsonDocument.Parse(item.PayloadJson);
            var payload = parsed.RootElement;
            return Text(payload, "idempotency_key") == item.IdempotencyKey &&
                Text(payload, "cashier_user_id", numberAllowed: true) == scope.UserId &&
                Text(payload, "stock_location_id") is { } location && scope.IncludesLocation(location);
        }
        catch (JsonException) { return false; }
    }

    private static bool Includes(BranchSyncScope scope, string stream, CloudSyncRemoteRecord record)
    {
        using var parsed = JsonDocument.Parse(record.PayloadJson);
        var row = parsed.RootElement;
        string Need(string field, bool numberAllowed = false) => Text(row, field, numberAllowed)
            ?? throw new CloudSyncTransportException("A scoped synchronization record lacks required identity.", retryable: false);
        if (Need("id", numberAllowed: true) != record.ServerId)
            throw new CloudSyncTransportException("A scoped synchronization record identity does not match.", retryable: false);

        return stream switch
        {
            "branches" => record.ServerId == scope.BranchId,
            "stock_locations" => Need("branch_id") == scope.BranchId && scope.IncludesLocation(record.ServerId),
            "inventory" => Need("branch_id") == scope.BranchId && scope.IncludesLocation(Need("stock_location_id")),
            "medicines" or "customers" or "suppliers" => true,
            _ => scope.IncludesLocation(Need("stock_location_id")),
        };
    }

    private static string? Text(JsonElement obj, string field, bool numberAllowed = false)
    {
        if (obj.ValueKind != JsonValueKind.Object) return null;
        // Reject ambiguous duplicate identity fields before authorizing a row.
        var values = obj.EnumerateObject().Where(property => property.NameEquals(field)).Take(2).ToArray();
        if (values.Length != 1) return null;
        var value = values[0].Value;
        return value.ValueKind switch
        {
            JsonValueKind.String when value.GetString() is { Length: > 0 } s => s,
            JsonValueKind.Number when numberAllowed && value.TryGetInt64(out _) => value.GetRawText(),
            _ => null,
        };
    }
}
