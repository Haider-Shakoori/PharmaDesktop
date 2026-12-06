using System.Text.Json;
using BusinessOS.Pharmacy.Application.Abstractions.Sync;

namespace BusinessOS.Pharmacy.Persistence.Branches;

public sealed record LocalProductBatchReference(
    string TenantId, Guid DatabaseInstanceId, string BranchId, string StockLocationId, string LocalBatchId);

public sealed record BranchProductBatchMapping(
    LocalProductBatchReference Local, string ServerProductBatchId, string ReconciliationReference);

/// <summary>
/// Trusted local lookup, never inferred from an inventory response or editable client input.
/// A reference identifies an audited reconciliation or the original exact materialization receipt.
/// </summary>
public interface IBranchProductBatchLinkage
{
    BranchProductBatchMapping? ReadVerifiedLocalLink(LocalProductBatchReference local);
    IReadOnlyList<BranchProductBatchMapping> ReadRecordedMappings(Guid databaseInstanceId);
}

/// <summary>
/// Candidate-only matcher. Does not register an identity, change stock, or make a request.
/// </summary>
public sealed class BranchProductBatchIdentityMatcher(IBranchProductBatchLinkage linkage, bool enabled = false)
{
    public BranchProductBatchMapping Match(BranchStockMetadataGrant requested, BranchStockMetadataGrant current,
        LocalProductBatchReference local, string stream, string protocol, string revision, CloudSyncRemoteRecord record)
    {
        if (!enabled || requested.DatabaseInstanceId == Guid.Empty || requested.AuthorityGeneration == Guid.Empty ||
            requested.DatabaseInstanceId != current.DatabaseInstanceId ||
            requested.AuthorityGeneration != current.AuthorityGeneration ||
            !requested.Scope.Matches(current.Scope) ||
            requested.DatabaseInstanceId != local.DatabaseInstanceId ||
            requested.Scope.TenantId != local.TenantId || requested.Scope.BranchId != local.BranchId ||
            !ValidLocalId(local.LocalBatchId) || !requested.Scope.IncludesLocation(local.StockLocationId) ||
            stream != "inventory" || protocol != "branch_sync_v1" || revision != requested.Scope.Revision)
            throw Rejected();

        using var json = Parse(record.PayloadJson);
        var payload = json.RootElement;
        var serverId = StringField(payload, "id");
        if (!CanonicalUlid(serverId) || serverId != record.ServerId ||
            StringField(payload, "branch_id") != local.BranchId ||
            StringField(payload, "stock_location_id") != local.StockLocationId ||
            Field(payload, "is_deleted").ValueKind != JsonValueKind.False)
            throw Rejected();

        var verified = linkage.ReadVerifiedLocalLink(local);
        if (verified is null || verified.Local != local || verified.ServerProductBatchId != serverId ||
            !ValidLocalId(verified.ReconciliationReference))
            throw Rejected();

        // The same local ID or server ULID must not mean a different pairing anywhere in
        // this installation, even across tenant/branch/location changes or case variants.
        var matching = linkage.ReadRecordedMappings(local.DatabaseInstanceId)
            .Where(row => string.Equals(row.Local.LocalBatchId, local.LocalBatchId, StringComparison.OrdinalIgnoreCase) ||
                          string.Equals(row.ServerProductBatchId, serverId, StringComparison.OrdinalIgnoreCase))
            .Take(2).ToArray();
        if (matching.Length > 1 || (matching.Length == 1 && matching[0] != verified))
            throw Rejected();

        return verified;
    }

    private static bool CanonicalUlid(string id) =>
        id.Length == 26 && id[0] is >= '0' and <= '7' &&
        (id == id.ToLowerInvariant() || id == id.ToUpperInvariant()) &&
        id.All(c => "0123456789ABCDEFGHJKMNPQRSTVWXYZ".Contains(char.ToUpperInvariant(c)));

    private static bool ValidLocalId(string value) =>
        value.Length is > 0 and <= 128 && !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl);

    private static InvalidOperationException Rejected() =>
        new("The exact branch product batch identity could not be verified.");

    private static JsonDocument Parse(string value)
    {
        try { return JsonDocument.Parse(value); }
        catch (JsonException) { throw Rejected(); }
    }

    private static JsonElement Field(JsonElement json, string key)
    {
        if (json.ValueKind != JsonValueKind.Object) throw Rejected();
        var matches = json.EnumerateObject().Where(p => p.NameEquals(key)).Take(2).ToArray();
        return matches.Length == 1 ? matches[0].Value : throw Rejected();
    }

    private static string StringField(JsonElement json, string key)
    {
        var field = Field(json, key);
        return field.ValueKind == JsonValueKind.String && field.GetString() is { } value ? value : throw Rejected();
    }
}
