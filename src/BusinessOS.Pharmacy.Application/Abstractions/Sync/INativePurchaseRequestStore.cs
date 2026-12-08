namespace BusinessOS.Pharmacy.Application.Abstractions.Sync;

/// <summary>Retains server-authoritative purchase commands separately from legacy outbox work.</summary>
public interface INativePurchaseRequestStore
{
    Task<CloudSyncOutboxItem?> PendingAsync(CancellationToken cancellationToken = default);
    Task RetainAsync(CloudSyncOutboxItem item, CancellationToken cancellationToken = default);
    Task RecordAcceptedAsync(string key, string serverId, CancellationToken cancellationToken = default);
}
