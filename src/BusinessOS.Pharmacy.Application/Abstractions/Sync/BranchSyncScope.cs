using System.Security.Cryptography;
using System.Text.Json;

namespace BusinessOS.Pharmacy.Application.Abstractions.Sync;

/// <summary>One fresh authenticated selection, not a source of permission in itself.</summary>
public sealed class BranchSyncScope
{
    private readonly HashSet<string> _locations;

    public BranchSyncScope(string tenantId, string userId, string activationId, string branchId,
        string revision, IEnumerable<string> locationIds, bool canPostSales, Guid accessStamp = default)
    {
        TenantId = RequireId(tenantId);
        UserId = RequireId(userId);
        ActivationId = RequireId(activationId);
        BranchId = RequireId(branchId);
        Revision = RequireRevision(revision);
        _locations = locationIds.Select(RequireId).ToHashSet(StringComparer.Ordinal);
        CanPostSales = canPostSales;
        AccessStamp = accessStamp;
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
    public Guid AccessStamp { get; }
    // Checkpoints survive re-selection, but delayed operations must not.
    public string ActiveScopeKey => AccessStamp == Guid.Empty ? ScopeKey : ScopeKey + ":" + AccessStamp.ToString("N");

    public IReadOnlyList<string> LocationIds => _locations.OrderBy(x => x, StringComparer.Ordinal).ToArray();

    public bool IncludesLocation(string id) => _locations.Contains(id);

    public bool Matches(BranchSyncScope current) => ActiveScopeKey == current.ActiveScopeKey &&
        CanPostSales == current.CanPostSales && _locations.SetEquals(current._locations);

    public static string RequireRevision(string revision) =>
        revision is { Length: 64 } && revision.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'))
            ? revision : throw new ArgumentException("A verified branch scope revision is required.");

    private static string RequireId(string id) =>
        !string.IsNullOrWhiteSpace(id) && id.Length <= 128 && id.All(c => !char.IsControl(c))
            ? id : throw new ArgumentException("The branch scope identity is incomplete.");
}

/// <summary>
/// Intentionally separate from the existing tenant-wide store. An implementation must
/// reject a stale active scope and expected checkpoint atomically with branch-aware writes.
/// Acknowledgements use the original tenant/actor, outbox ID and idempotency key.
/// Unknown-owner or unsupported events must remain durable and untouched.
/// </summary>
public interface IBranchCloudSyncStore
{
    bool CanAcceptOperationalPushes => false;
    Task<string?> ReadCheckpointAsync(BranchSyncScope scope, string stream, CancellationToken cancellationToken);
    Task ApplyPageAsync(BranchSyncScope scope, string stream, string? expectedCursor, string? nextCursor,
        IReadOnlyList<CloudSyncRemoteRecord> records, CancellationToken cancellationToken);
    Task AcceptOriginalAsync(BranchSyncScope scope, CloudSyncOutboxItem original,
        string? serverId, DateTimeOffset? serverUpdatedAt, CancellationToken cancellationToken);
}


/// <summary>Original operational sales only. No legacy fallback or event rewriting.</summary>
public interface IBranchOriginalSaleOutbox
{
    Task<IReadOnlyList<CloudSyncOutboxItem>> ReadPendingAsync(BranchSyncScope expected, CancellationToken ct = default);
    Task AcceptOriginalAsync(BranchSyncScope expected, CloudSyncOutboxItem original,
        string? serverId, DateTimeOffset? serverUpdatedAt, CancellationToken ct = default);
}
