namespace BusinessOS.Pharmacy.Application.Abstractions.Sync;

public interface ICloudSyncStore
{
    Task<IReadOnlyList<CloudSyncOutboxItem>> GetPendingAsync(
        string tenantId,
        string actorUserId,
        int take,
        DateTimeOffset now,
        CancellationToken cancellationToken = default);

    Task<int> RepairReferenceConflictsAsync(
        string tenantId,
        string actorUserId,
        CancellationToken cancellationToken = default);

    Task MarkAcceptedAsync(
        string tenantId,
        string idempotencyKey,
        string? serverId,
        DateTimeOffset? serverUpdatedAt,
        CancellationToken cancellationToken = default);

    Task MarkRejectedAsync(
        string tenantId,
        string idempotencyKey,
        string code,
        string message,
        bool retryable,
        DateTimeOffset? nextAttemptAt,
        CancellationToken cancellationToken = default);

    Task DeferAsync(
        string tenantId,
        IReadOnlyCollection<string> idempotencyKeys,
        string message,
        DateTimeOffset nextAttemptAt,
        CancellationToken cancellationToken = default);

    Task<string?> GetCursorAsync(
        string tenantId,
        string stream,
        CancellationToken cancellationToken = default);

    Task SaveRemotePageAsync(
        string tenantId,
        string stream,
        string? nextCursor,
        IReadOnlyList<CloudSyncRemoteRecord> records,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<CloudSyncRemoteRecord>> GetRemoteRecordsAsync(
        string tenantId,
        string stream,
        int take = 2000,
        CancellationToken cancellationToken = default);

    Task<CloudSyncQueueSnapshot> GetQueueSnapshotAsync(
        string tenantId,
        string actorUserId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<CloudSyncConflictItem>> GetConflictsAsync(
        string tenantId,
        int take,
        CancellationToken cancellationToken = default);

    Task<bool> RetryConflictAsync(
        string tenantId,
        string idempotencyKey,
        CancellationToken cancellationToken = default);

    Task<bool> DismissConflictAsync(
        string tenantId,
        string idempotencyKey,
        CancellationToken cancellationToken = default);
}

public interface ICloudSyncService
{
    Task<CloudSyncRunResult> SyncOnceAsync(
        CancellationToken cancellationToken = default);

    Task<CloudSyncPlatformPolicySnapshot> GetPlatformPolicyAsync(
        CancellationToken cancellationToken = default);

    CloudSyncRunResult LastResult { get; }

    IReadOnlyList<CloudSyncHistoryEntry> GetCurrentSessionHistory() => [];

    event Action<CloudSyncRunResult>? ResultUpdated;

    Task<CloudSyncConflictReview> GetConflictReviewAsync(
        CancellationToken cancellationToken = default);

    Task<CloudSyncConflictReview> RetryConflictAsync(
        string idempotencyKey,
        CancellationToken cancellationToken = default);

    Task<CloudSyncConflictReview> DismissConflictAsync(
        string idempotencyKey,
        CancellationToken cancellationToken = default);
}

public sealed record CloudSyncPlatformPolicySnapshot(
    bool Enabled,
    string ManagedBy,
    string Message,
    DateTimeOffset? CheckedAt = null);

public sealed record CloudSyncConflictItem(
    string IdempotencyKey,
    string EventType,
    string ActorUserId,
    string? LocalId,
    string? BusinessDate,
    string? ErrorCode,
    string? ErrorMessage,
    int AttemptCount,
    DateTimeOffset CreatedAt,
    bool CanRetry);

public sealed record CloudSyncConflictReview(
    IReadOnlyList<CloudSyncConflictItem> Conflicts,
    string Message)
{
    public static CloudSyncConflictReview Unavailable(string message) =>
        new([], message);
}

public sealed record CloudSyncOutboxItem(
    string Id,
    string TenantId,
    string ActorUserId,
    string EventType,
    string IdempotencyKey,
    string PayloadJson,
    int AttemptCount,
    DateTimeOffset CreatedAt);

public sealed record CloudSyncRemoteRecord(
    string ServerId,
    string PayloadJson,
    DateTimeOffset? ServerUpdatedAt);

public sealed record CloudSyncQueueSnapshot(
    int Pending,
    int Conflicts,
    int Failed,
    DateTimeOffset? OldestPendingAt);

public enum CloudSyncRunState
{
    NeverRun = 0,
    DisabledForClientTerminal = 1,
    WaitingForSignIn = 2,
    Offline = 3,
    Synced = 4,
    Conflicts = 5,
    LicenseRejected = 6,
    Failed = 7,
    DisabledByPlatform = 8,
}

public sealed record CloudSyncRunResult(
    CloudSyncRunState State,
    string Message,
    DateTimeOffset? AttemptedAt = null,
    DateTimeOffset? SucceededAt = null,
    int Pushed = 0,
    int Pulled = 0,
    int Conflicts = 0,
    string? Details = null)
{
    public static CloudSyncRunResult Initial { get; } =
        new(CloudSyncRunState.NeverRun, "Cloud synchronization has not run yet.");
}

/// <summary>Sanitized, transient sync telemetry; never contains a payload, error detail or credential.</summary>
public sealed record CloudSyncHistoryEntry(DateTimeOffset AttemptedAt, CloudSyncRunState State, int Pushed, int Pulled, int Conflicts);
