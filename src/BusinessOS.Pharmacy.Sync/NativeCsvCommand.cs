using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using BusinessOS.Pharmacy.Application.Abstractions.Sync;

namespace BusinessOS.Pharmacy.Sync;

public sealed record NativeCsvImportReceipt(string IdempotencyKey, int Created, int Skipped);

/// <summary>Retain exact CSV bytes and identity before any authenticated network submission.</summary>
public sealed class NativeCsvCommand
{
    private NativeCsvCommand(string revision, CloudSyncOutboxItem item)
    {
        ScopeRevision = revision;
        Event = item;
    }

    public string ScopeRevision { get; }
    public CloudSyncOutboxItem Event { get; }

    public static NativeCsvCommand Create(string tenant, string actor, string revision, Guid key,
        string kind, string? locationId, string csv, DateTimeOffset createdAt)
    {
        ValidateScope(revision, kind, locationId);
        ArgumentException.ThrowIfNullOrWhiteSpace(tenant);
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        if (key == Guid.Empty || string.IsNullOrWhiteSpace(csv) || Encoding.UTF8.GetByteCount(csv) > 48000)
            throw new ArgumentException("Select a nonempty UTF-8 CSV no larger than 48 KB.");
        var payload = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["idempotency_key"] = key.ToString(), ["actor_id"] = actor,
            ["scope_revision"] = revision, ["kind"] = kind, ["location_id"] = locationId, ["csv"] = csv
        });
        if (payload.Length > 65536) throw new ArgumentException("CSV request exceeds local retention limit.");
        return new NativeCsvCommand(revision, new CloudSyncOutboxItem(key.ToString(), tenant, actor,
            "native.csv.import.v1", key.ToString(), payload, 0, createdAt));
    }

    public static NativeCsvCommand Restore(CloudSyncOutboxItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        using var json = JsonDocument.Parse(item.PayloadJson);
        var p = json.RootElement;
        if (item.EventType != "native.csv.import.v1" ||
            !Guid.TryParse(item.IdempotencyKey, out var key) ||
            p.GetProperty("actor_id").GetString() != item.ActorUserId ||
            p.GetProperty("idempotency_key").GetString() != item.IdempotencyKey)
            throw new InvalidOperationException("Retained CSV identity requires reconciliation.");
        var revision = p.GetProperty("scope_revision").GetString()!;
        var rebuilt = Create(item.TenantId, item.ActorUserId, revision, key,
            p.GetProperty("kind").GetString()!, p.GetProperty("location_id").GetString(),
            p.GetProperty("csv").GetString()!, item.CreatedAt);
        if (rebuilt.Event.PayloadJson != item.PayloadJson)
            throw new InvalidOperationException("Retained CSV payload changed.");
        return new NativeCsvCommand(revision, item);
    }

    public static void ValidateScope(string revision, string kind, string? locationId)
    {
        if (!Regex.IsMatch(revision, "^[a-f0-9]{64}$") ||
            (kind == "medicines" ? locationId is not null :
                kind != "inventory" || locationId is null || !Regex.IsMatch(locationId, "^[0-9A-HJKMNP-TV-Z]{26}$", RegexOptions.IgnoreCase)))
            throw new ArgumentException("Current scope and an authorized import location are required.");
    }
}

public sealed class NativeCsvCommandJournal(INativePurchaseRequestStore store, CloudSyncClient client)
{
    public async Task<NativeCsvImportReceipt> SubmitAsync(NativeCsvCommand command,
        string token, string currentScopeRevision, CancellationToken cancellationToken = default)
    {
        if (command.ScopeRevision != currentScopeRevision)
            throw new InvalidOperationException("Refresh current branch authority.");
        await store.RetainAsync(command.Event, cancellationToken);
        return await SendAsync(command, token, cancellationToken);
    }

    public async Task<NativeCsvImportReceipt?> RetryAsync(string token, string currentScopeRevision,
        CancellationToken cancellationToken = default)
    {
        var item = await store.PendingAsync(cancellationToken);
        if (item is null) return null;
        var command = NativeCsvCommand.Restore(item);
        if (command.ScopeRevision != currentScopeRevision)
            throw new InvalidOperationException("Original CSV scope changed. Request retained.");
        return await SendAsync(command, token, cancellationToken);
    }

    private async Task<NativeCsvImportReceipt> SendAsync(NativeCsvCommand command, string token,
        CancellationToken cancellationToken)
    {
        var receipt = await client.ImportCsvAsync(token, command, cancellationToken);
        await store.RecordAcceptedAsync(receipt.IdempotencyKey, receipt.IdempotencyKey, cancellationToken);
        return receipt;
    }
}
