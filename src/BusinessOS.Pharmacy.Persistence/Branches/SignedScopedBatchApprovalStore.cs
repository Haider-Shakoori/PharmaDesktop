using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using BusinessOS.Pharmacy.Application.Abstractions.Branches;

namespace BusinessOS.Pharmacy.Persistence.Branches;

// This context must come from the authenticated, current approval service, never from
// the local approval database or a caller-provided import ticket. The callback must
// serialize permission/selection changes with consumption of the approval.
public sealed record ScopedBatchApprovalContext(string DeviceId, DateTimeOffset TrustedNow,
    IReadOnlySet<string> ActiveSourceRecords);

public interface IScopedBatchApprovalAuthority
{
    T WithCurrent<T>(BranchStockMetadataGrant grant, Func<ScopedBatchApprovalContext, T> consume);
}

public sealed record SignedScopedBatchApproval(string Protocol, string SourceRecord, string UserId,
    string ActivationId, string DeviceId, string ScopeRevision, DateTimeOffset IssuedAt,
    DateTimeOffset ExpiresAt, ScopedBatchOriginTicket Ticket, string BatchContentSha256);

// The approval signing key is independently configured, not taken from the envelope.
// SQLite is durable storage only: neither a stored row nor its lookup key is proof.
// No registration in the normal/standalone host is performed by this opt-in component.
public sealed class SignedScopedBatchApprovalStore(string connectionString, IScopedBatchApprovalSignatureVerifier signatures,
    IScopedBatchApprovalAuthority authority, bool enabled = false)
    : IScopedBatchOriginTicketStore, IBranchProductBatchOriginVerifier
{
    private static readonly JsonSerializerOptions Json = new()
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 8,
    };

    public void SaveToken(BranchStockMetadataGrant grant, string token)
    {
        DemandEnabled();
        if (token is not { Length: > 0 and <= 24000 }) throw Denied();
        var pieces = token.Split('.');
        if (pieces.Length != 3 || pieces[0] != "v1") throw Denied();
        try
        {
            byte[] Decode(string value)
            {
                if (value.Length == 0 || value.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_'))) throw Denied();
                var raw = Convert.FromBase64String(value.Replace('-', '+').Replace('_', '/') + new string('=', (4 - value.Length % 4) % 4));
                if (Convert.ToBase64String(raw).TrimEnd('=').Replace('+', '-').Replace('/', '_') != value) throw Denied();
                return raw;
            }
            Save(grant, new UTF8Encoding(false, true).GetString(Decode(pieces[1])), Convert.ToBase64String(Decode(pieces[2])));
        }
        catch (Exception error) when (error is FormatException or DecoderFallbackException) { throw Denied(); }
    }

    public void Save(BranchStockMetadataGrant grant, string payload, string signature)
    {
        DemandEnabled();
        authority.WithCurrent(grant, current =>
        {
            var approved = Verify(grant, current, payload, signature);
            using var db = Open();
            using var tx = db.BeginTransaction();
            using var command = db.CreateCommand();
            command.Transaction = tx;
            command.CommandText = """
                CREATE TABLE IF NOT EXISTS scoped_batch_approvals (
                    approval_key TEXT PRIMARY KEY, payload TEXT NOT NULL, signature TEXT NOT NULL);
                INSERT INTO scoped_batch_approvals(approval_key,payload,signature)
                    VALUES ($key,$payload,$signature) ON CONFLICT(approval_key) DO NOTHING;
                """;
            command.Parameters.AddWithValue("$key", Key(grant, approved.Ticket.Mapping.ServerProductBatchId));
            command.Parameters.AddWithValue("$payload", payload);
            command.Parameters.AddWithValue("$signature", signature);
            command.ExecuteNonQuery();
            command.CommandText = "SELECT payload,signature FROM scoped_batch_approvals WHERE approval_key=$key";
            string oldPayload, oldSignature;
            using (var row = command.ExecuteReader())
            {
                if (!row.Read()) throw Denied();
                oldPayload = row.GetString(0);
                oldSignature = row.GetString(1);
            }
            if (oldPayload != payload)
            {
                // Renewal may extend time, never change the approved identities or bytes.
                // Preserve the old signed document for audit and reject older replay.
                var oldTime = JsonSerializer.Deserialize<SignedScopedBatchApproval>(oldPayload, Json)?.IssuedAt ?? throw Denied();
                var old = Verify(grant, current with { TrustedNow = oldTime }, oldPayload, oldSignature);
                if (approved.IssuedAt <= old.IssuedAt || approved.ExpiresAt <= old.ExpiresAt ||
                    approved != (old with { IssuedAt = approved.IssuedAt, ExpiresAt = approved.ExpiresAt })) throw Denied();
                command.CommandText = """
                    CREATE TABLE IF NOT EXISTS scoped_batch_approval_history (
                        approval_key TEXT NOT NULL, payload TEXT NOT NULL, signature TEXT NOT NULL,
                        PRIMARY KEY(approval_key,payload));
                    INSERT INTO scoped_batch_approval_history VALUES ($key,$oldPayload,$oldSignature);
                    UPDATE scoped_batch_approvals SET payload=$payload,signature=$signature WHERE approval_key=$key;
                    """;
                command.Parameters.AddWithValue("$oldPayload", oldPayload);
                command.Parameters.AddWithValue("$oldSignature", oldSignature);
                command.ExecuteNonQuery();
            }
            tx.Commit();
            return true;
        });
    }

    public ScopedBatchOriginTicket? ReadAuthorized(BranchStockMetadataGrant grant, string exactServerBatchId)
    {
        if (!enabled) return null;
        return authority.WithCurrent(grant, current => Read(grant, current, exactServerBatchId)?.Ticket);
    }

    public void DemandVerified(BranchStockMetadataGrant grant, BranchProductBatchMapping mapping,
        BranchProductBatchEvidence evidence) => Demand(grant, mapping, evidence, null);

    public void DemandVerifiedOrigin(BranchStockMetadataGrant grant, BranchProductBatchMapping mapping,
        BranchProductBatchEvidence evidence, string batchContentSha256) => Demand(grant, mapping, evidence, batchContentSha256);

    private void Demand(BranchStockMetadataGrant grant, BranchProductBatchMapping mapping,
        BranchProductBatchEvidence evidence, string? digest)
    {
        DemandEnabled();
        authority.WithCurrent(grant, current =>
        {
            var approval = Read(grant, current, mapping.ServerProductBatchId) ?? throw Denied();
            if (approval.Ticket.Mapping != mapping || approval.Ticket.Evidence != evidence ||
                (digest is not null && approval.BatchContentSha256 != digest)) throw Denied();
            return true;
        });
    }

    private SignedScopedBatchApproval? Read(BranchStockMetadataGrant grant, ScopedBatchApprovalContext current, string server)
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='scoped_batch_approvals'";
        if (command.ExecuteScalar() is null) return null;
        command.CommandText = "SELECT payload,signature FROM scoped_batch_approvals WHERE approval_key=$key";
        command.Parameters.AddWithValue("$key", Key(grant, server));
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;
        var approval = Verify(grant, current, reader.GetString(0), reader.GetString(1));
        if (approval.Ticket.Mapping.ServerProductBatchId != server) throw Denied();
        return approval;
    }

    private SignedScopedBatchApproval Verify(BranchStockMetadataGrant grant, ScopedBatchApprovalContext current,
        string payload, string signature)
    {
        try
        {
            if (payload.Length is 0 or > 16384 || signature.Length is 0 or > 2048) throw Denied();
            if (!signatures.Verify(Encoding.UTF8.GetBytes(payload), Convert.FromBase64String(signature))) throw Denied();
            using var document = JsonDocument.Parse(payload);
            DemandUniqueProperties(document.RootElement);
            var approval = JsonSerializer.Deserialize<SignedScopedBatchApproval>(payload, Json) ?? throw Denied();
            var ticket = approval.Ticket ?? throw Denied();
            var mapping = ticket.Mapping ?? throw Denied();
            var local = mapping.Local ?? throw Denied();
            if (approval.Protocol != "desktop_scoped_batch_approval_v1" ||
                string.IsNullOrWhiteSpace(approval.SourceRecord) || !current.ActiveSourceRecords.Contains(approval.SourceRecord) ||
                approval.SourceRecord != ticket.Evidence?.LocalAuditReference ||
                approval.SourceRecord != mapping.ReconciliationReference ||
                ticket.Evidence.Kind is not (BranchProductBatchEvidenceKind.VerifiedOriginalLineage or BranchProductBatchEvidenceKind.AuditedExplicitReconciliation) ||
                string.IsNullOrWhiteSpace(ticket.Evidence.BackendIdentityReference) ||
                approval.UserId != grant.Scope.UserId || approval.ActivationId != grant.Scope.ActivationId ||
                string.IsNullOrWhiteSpace(current.DeviceId) || approval.DeviceId != current.DeviceId ||
                approval.ScopeRevision != grant.Scope.Revision || grant.AuthorityGeneration == Guid.Empty ||
                grant.DatabaseInstanceId == Guid.Empty || local.DatabaseInstanceId != grant.DatabaseInstanceId ||
                local.TenantId != grant.Scope.TenantId || local.BranchId != grant.Scope.BranchId ||
                !grant.Scope.IncludesLocation(local.StockLocationId) ||
                string.IsNullOrWhiteSpace(local.LocalBatchId) || string.IsNullOrWhiteSpace(mapping.ServerProductBatchId) ||
                string.IsNullOrWhiteSpace(ticket.LocalMedicineId) || string.IsNullOrWhiteSpace(ticket.ServerMedicineId) ||
                !Digest(ticket.RemoteJsonSha256) || !Digest(approval.BatchContentSha256) ||
                approval.IssuedAt.Offset != TimeSpan.Zero || approval.ExpiresAt.Offset != TimeSpan.Zero ||
                approval.ExpiresAt <= approval.IssuedAt || approval.ExpiresAt - approval.IssuedAt > TimeSpan.FromMinutes(5) ||
                current.TrustedNow < approval.IssuedAt || current.TrustedNow >= approval.ExpiresAt) throw Denied();
            return approval;
        }
        catch (Exception e) when (e is JsonException or CryptographicException or FormatException or ArgumentException)
        { throw Denied(); }
    }

    private static void DemandUniqueProperties(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                if (!names.Add(property.Name)) throw Denied();
                DemandUniqueProperties(property.Value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
            foreach (var child in element.EnumerateArray()) DemandUniqueProperties(child);
    }

    private static bool Digest(string value) => value is { Length: 64 } &&
        value.All(c => c is >= '0' and <= '9' or >= 'A' and <= 'F');
    private static string Key(BranchStockMetadataGrant grant, string server) => Convert.ToHexString(
        SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new[]
        { grant.Scope.ScopeKey, grant.DatabaseInstanceId.ToString("D"), server })));
    private SqliteConnection Open()
    {
        var db = new SqliteConnection(connectionString);
        db.Open();
        return db;
    }
    private void DemandEnabled() { if (!enabled) throw Denied(); }
    private static UnauthorizedAccessException Denied() => new("The exact inventory import approval is unavailable or no longer authorized.");
}
