using BusinessOS.Pharmacy.Application.Abstractions.Sync;

namespace BusinessOS.Pharmacy.Sync;

public interface ICloudSyncTransport
{
    Task<CloudSyncPlatformPolicy> GetPolicyAsync(
        string accessToken,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<CloudSyncPushAcknowledgement>> PushAsync(
        string accessToken,
        IReadOnlyList<CloudSyncOutboxItem> events,
        CancellationToken cancellationToken = default);

    Task<CloudSyncPullPage> PullAsync(
        string accessToken,
        string stream,
        string? cursor,
        int limit,
        CancellationToken cancellationToken = default);
}

public sealed record CloudSyncPlatformPolicy(
    bool Enabled,
    string ManagedBy,
    string Message,
    DateTimeOffset ServerTime);

public sealed record CloudSyncPushAcknowledgement(
    string IdempotencyKey,
    string Status,
    string? Code,
    string? Message,
    bool Retryable,
    string? ServerId,
    DateTimeOffset? ServerUpdatedAt)
{
    public bool RequiresReconciliation { get; init; }
    public CloudSyncBranchAdjustmentReceipt? BranchAdjustmentReceipt { get; init; }
}

/// <summary>Opaque scoped transport evidence; never authority to accept a local row without signature verification.</summary>
public sealed record CloudSyncBranchAdjustmentReceipt(
    string LocalId, string ServerId, string IdempotencyKey, string AcceptanceId, string AcceptanceReceipt)
{
    public override string ToString() => "[Opaque branch adjustment receipt]";
}

public sealed record CloudSyncPullPage(
    string Stream,
    IReadOnlyList<CloudSyncRemoteRecord> Records,
    string? NextCursor,
    bool HasMore,
    DateTimeOffset ServerTime);

public sealed class CloudSyncTransportException(
    string message,
    bool retryable,
    Exception? innerException = null)
    : Exception(message, innerException)
{
    public bool Retryable { get; } = retryable;
}

public sealed class CloudSyncAuthorizationException(string message)
    : Exception(message);
