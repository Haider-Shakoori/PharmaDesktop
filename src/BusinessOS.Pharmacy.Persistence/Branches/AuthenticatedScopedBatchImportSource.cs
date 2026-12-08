using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BusinessOS.Pharmacy.Application.Abstractions.Sync;

namespace BusinessOS.Pharmacy.Persistence.Branches;

public sealed record ScopedBatchOriginTicket(BranchProductBatchMapping Mapping, BranchProductBatchEvidence Evidence,
    string ServerMedicineId, string LocalMedicineId, string RemoteJsonSha256, string? CursorBefore);

// Resolves an independently authorized local creation decision. It must not mint tickets
// from a caller-supplied batch number, a legacy cache, or equality of IDs.
public interface IScopedBatchOriginTicketStore
{
    ScopedBatchOriginTicket? ReadAuthorized(BranchStockMetadataGrant grant, string exactServerBatchId);
}

// Pull once from the authenticated scoped inventory transport at the approved checkpoint.
// Do not scan, advance a shared cursor, or switch to a legacy stream if the evidence is missing.
public sealed class AuthenticatedScopedBatchImportSource(
    IScopedBatchOriginTicketStore tickets,
    Func<BranchStockMetadataGrant, string?, CancellationToken, Task<IReadOnlyList<CloudSyncRemoteRecord>>> readScopedPage)
    : IScopedBranchBatchImportSource
{
    public const int PageSize = 32;

    public async Task<ScopedBranchBatchImport?> ReadVerifiedAsync(BranchStockMetadataGrant grant,
        string serverBatchId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var ticket = tickets.ReadAuthorized(grant, serverBatchId);
        if (ticket is null) return null;
        var local = ticket.Mapping.Local;
        if (ticket.Mapping.ServerProductBatchId != serverBatchId ||
            local.TenantId != grant.Scope.TenantId || local.DatabaseInstanceId != grant.DatabaseInstanceId ||
            local.BranchId != grant.Scope.BranchId || !grant.Scope.IncludesLocation(local.StockLocationId) ||
            ticket.Evidence.Kind is not (BranchProductBatchEvidenceKind.VerifiedOriginalLineage or BranchProductBatchEvidenceKind.AuditedExplicitReconciliation) ||
            ticket.Evidence.LocalAuditReference != ticket.Mapping.ReconciliationReference ||
            ticket.CursorBefore is { Length: > 1000 } ||
            ticket.RemoteJsonSha256 is not { Length: 64 } hash || hash.Any(c => c is not (>= '0' and <= '9' or >= 'A' and <= 'F')))
            return null;
        var page = await readScopedPage(grant, ticket.CursorBefore, ct).ConfigureAwait(false);
        if (page.Count > PageSize) return null;
        var relevant = page.Where(item => string.Equals(item.ServerId, serverBatchId, StringComparison.OrdinalIgnoreCase))
            .Take(2).ToArray();
        if (relevant.Length != 1 || relevant[0].ServerId != serverBatchId ||
            relevant[0].PayloadJson is not { Length: > 0 and <= 8192 } json ||
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json))) != hash ||
            tickets.ReadAuthorized(grant, serverBatchId) != ticket)
            return null;
        return Decode(json, ticket);
    }

    private static ScopedBranchBatchImport? Decode(string json, ScopedBatchOriginTicket ticket)
    {
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 2 });
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var prop in doc.RootElement.EnumerateObject())
                if (!fields.TryAdd(prop.Name, prop.Value)) return null;

            string? Text(string name) => fields.TryGetValue(name, out var data) &&
                data.ValueKind == JsonValueKind.String ? data.GetString() : null;
            bool Null(string name) => fields.TryGetValue(name, out var data) && data.ValueKind == JsonValueKind.Null;
            decimal Quantity(string field) => decimal.TryParse(Text(field), NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out var value) ? value : throw new FormatException();
            DateOnly? Date(string field) => Null(field) ? null :
                DateOnly.ParseExact(Text(field) ?? throw new FormatException(), "yyyy-MM-dd", CultureInfo.InvariantCulture);
            DateTimeOffset Epoch(string field) => DateTimeOffset.Parse(Text(field) ?? throw new FormatException(),
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);

            var local = ticket.Mapping.Local;
            if (Text("id") != ticket.Mapping.ServerProductBatchId || Text("medicine_id") != ticket.ServerMedicineId ||
                Text("branch_id") != local.BranchId || Text("stock_location_id") != local.StockLocationId ||
                !fields.TryGetValue("is_deleted", out var deleted) || deleted.ValueKind != JsonValueKind.False ||
                !Null("supplier_id") || !Null("purchase_order_id") || !Null("goods_receipt_id") || !Null("last_movement_at"))
                return null;

            return new(ticket.Mapping, ticket.Evidence, ticket.LocalMedicineId, Text("batch_key") ?? throw new FormatException(),
                string.IsNullOrEmpty(Text("batch_number")) ? null : Text("batch_number"), Date("manufactured_at"), Date("expires_at"),
                Text("status") ?? throw new FormatException(), Quantity("received_quantity"), Quantity("available_quantity"),
                Quantity("purchase_cost"), Null("sale_price") ? null : Quantity("sale_price"),
                Epoch("server_created_at"), Epoch("server_updated_at"));
        }
        catch (Exception e) when (e is JsonException or FormatException or ArgumentException or OverflowException)
        {
            return null;
        }
    }
}
