using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using BusinessOS.Pharmacy.Domain.Authentication;
using NSec.Cryptography;

namespace BusinessOS.Pharmacy.Licensing;

/// <summary>
/// Receipt validation only. The adapter supplies the protected pending snapshot,
/// historically verified staging grant, a freshly minted and verified current
/// branch grant bound to the current signed session, and trusted time. Never use a receipt to create or change them.
/// </summary>
public sealed class DesktopBranchAdjustmentAcceptanceVerifier
{
    private const string Purpose = "desktop_branch_adjustment_acceptance";
    private static readonly HashSet<string> Fields = new(StringComparer.Ordinal)
    {
        "v", "purpose", "schema_version", "acceptance_id", "tenant_id", "user_id", "activation_id",
        "device_id", "platform", "database_instance_id", "branch_id", "stock_location_id",
        "server_product_batch_id", "idempotency_key", "local_id", "original_payload_sha256",
        "scope_revision", "server_id", "issued_at", "expires_at",
    };
    private readonly PublicKey _primary;

    public DesktopBranchAdjustmentAcceptanceVerifier(string trustedPrimarySigningPublicKey)
    {
        try
        {
            if (trustedPrimarySigningPublicKey is not { Length: 44 }) throw Invalid();
            var raw = Convert.FromBase64String(trustedPrimarySigningPublicKey);
            if (raw.Length != SignatureAlgorithm.Ed25519.PublicKeySize ||
                Convert.ToBase64String(raw) != trustedPrimarySigningPublicKey) throw Invalid();
            _primary = PublicKey.Import(SignatureAlgorithm.Ed25519, raw, KeyBlobFormat.RawPublicKey);
        }
        catch (Exception error) when (error is FormatException or ArgumentException) { throw Invalid(); }
    }

    public VerifiedBranchAdjustmentAcceptance Verify(string token, BranchAdjustmentAcceptanceExpectation expected,
        VerifiedOfflineBranchGrant stagedGrant, VerifiedOfflineBranchGrant currentGrant,
        UserSessionSnapshot currentSession, DateTimeOffset trustedNow,
        BranchAdjustmentAcceptanceIdentity? previous = null)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(stagedGrant);
        ArgumentNullException.ThrowIfNull(currentGrant);
        ArgumentNullException.ThrowIfNull(currentSession);
        if (!ValidIdentifier(expected.BranchId) || !ValidIdentifier(expected.StockLocationId) ||
            !ValidUlid(expected.ServerProductBatchId) || !ValidGuid(expected.LocalId) ||
            expected.DatabaseInstanceId == Guid.Empty || !Hex(expected.OriginalPayloadSha256, lower: false) ||
            !Hex(expected.ScopeRevision, lower: true) || expected.IdempotencyKey != $"inventory-adjustment:{expected.LocalId}:posted" ||
            expected.StagedAt < stagedGrant.IssuedAt || expected.StagedAt >= stagedGrant.ExpiresAt ||
            expected.StagedAt > trustedNow || trustedNow < currentSession.IssuedAt || trustedNow >= currentSession.ExpiresAt ||
            stagedGrant.UserId < 1 || currentSession.UserId != stagedGrant.UserId.ToString(CultureInfo.InvariantCulture) ||
            stagedGrant.TenantId != currentSession.TenantId || stagedGrant.ActivationId != currentSession.ActivationId ||
            stagedGrant.DeviceId != currentSession.DeviceId || stagedGrant.Revision != expected.ScopeRevision ||
            !stagedGrant.BranchIds.Contains(expected.BranchId, StringComparer.Ordinal) ||
            !stagedGrant.LocationBranches.TryGetValue(expected.StockLocationId, out var stagedBranch) || stagedBranch != expected.BranchId ||
            !stagedGrant.Permissions.Contains("inventory.adjust", StringComparer.Ordinal) ||
            !currentSession.Permissions.Contains("inventory.adjust", StringComparer.Ordinal) ||
            !CurrentGrantAllows(currentGrant, expected, currentSession, trustedNow))
            throw Invalid();

        if (token is not { Length: > 0 and <= 8192 }) throw Invalid();
        var pieces = token.Split('.');
        if (pieces.Length != 3 || pieces[0] != "v1" || pieces[2].Length != 86) throw Invalid();
        var body = Decode(pieces[1]);
        var sig = Decode(pieces[2]);
        if (body.Length > 8192 || sig.Length != SignatureAlgorithm.Ed25519.SignatureSize ||
            !SignatureAlgorithm.Ed25519.Verify(_primary, body, sig))
            throw Invalid();

        try
        {
            using var document = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 2 });
            var claims = document.RootElement;
            if (claims.ValueKind != JsonValueKind.Object) throw Invalid();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var claim in claims.EnumerateObject())
                if (!Fields.Contains(claim.Name) || !seen.Add(claim.Name)) throw Invalid();
            if (seen.Count != Fields.Count || Number(claims, "v") != 1 || Number(claims, "schema_version") != 1 ||
                Text(claims, "purpose") != Purpose || Text(claims, "platform") != "windows")
                throw Invalid();

            var id = Text(claims, "acceptance_id");
            var server = Text(claims, "server_id");
            var tenant = Text(claims, "tenant_id");
            var user = Text(claims, "user_id");
            var activation = Text(claims, "activation_id");
            var device = Text(claims, "device_id");
            var db = Text(claims, "database_instance_id");
            var branch = Text(claims, "branch_id");
            var location = Text(claims, "stock_location_id");
            var batch = Text(claims, "server_product_batch_id");
            var key = Text(claims, "idempotency_key");
            var local = Text(claims, "local_id");
            var digest = Text(claims, "original_payload_sha256");
            var revision = Text(claims, "scope_revision");
            var issued = Number(claims, "issued_at");
            var expires = Number(claims, "expires_at");
            var now = trustedNow.ToUnixTimeSeconds();

            if (!Hex(id, lower: true) || !ValidUlid(server) || !ValidIdentifier(tenant) ||
                !ValidIdentifier(activation) || !ValidIdentifier(device) ||
                tenant != currentSession.TenantId || user != currentSession.UserId ||
                activation != currentSession.ActivationId || device != currentSession.DeviceId ||
                !Guid.TryParseExact(db, "D", out var databaseId) || databaseId != expected.DatabaseInstanceId ||
                branch != expected.BranchId || location != expected.StockLocationId || batch != expected.ServerProductBatchId ||
                key != expected.IdempotencyKey || local != expected.LocalId || digest != expected.OriginalPayloadSha256 ||
                revision != currentGrant.Revision || issued < expected.StagedAt.ToUnixTimeSeconds() ||
                issued < currentSession.IssuedAt.ToUnixTimeSeconds() || issued > now ||
                expires <= now || expires <= issued || expires - issued > 300 ||
                expires > currentSession.ExpiresAt.ToUnixTimeSeconds())
                throw Invalid();

            var identity = new BranchAdjustmentAcceptanceIdentity(id, server);
            if (previous is not null && previous != identity) throw Invalid();

            return new VerifiedBranchAdjustmentAcceptance(identity, tenant, user, activation, device, databaseId,
                branch, location, batch, key, local, digest, revision, DateTimeOffset.FromUnixTimeSeconds(issued),
                DateTimeOffset.FromUnixTimeSeconds(expires));
        }
        catch (JsonException) { throw Invalid(); }
    }

    private static bool CurrentGrantAllows(VerifiedOfflineBranchGrant current, BranchAdjustmentAcceptanceExpectation pending,
        UserSessionSnapshot session, DateTimeOffset now) =>
        current.UserId > 0 && current.UserId.ToString(CultureInfo.InvariantCulture) == session.UserId &&
        current.TenantId == session.TenantId && current.ActivationId == session.ActivationId &&
        current.DeviceId == session.DeviceId && Hex(current.Revision, lower: true) &&
        current.IssuedAt >= session.IssuedAt && current.IssuedAt <= now &&
        now - current.IssuedAt <= TimeSpan.FromMinutes(5) && current.ExpiresAt > now &&
        current.ExpiresAt <= session.ExpiresAt &&
        current.BranchIds.Contains(pending.BranchId, StringComparer.Ordinal) &&
        current.LocationBranches.TryGetValue(pending.StockLocationId, out var currentBranch) &&
        currentBranch == pending.BranchId && current.Permissions.Contains("inventory.adjust", StringComparer.Ordinal);

    private static long Number(JsonElement parent, string field)
    {
        var value = parent.GetProperty(field);
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out var parsed) ||
            parsed is < 1 or > 253402300799 || value.GetRawText() != parsed.ToString(CultureInfo.InvariantCulture))
            throw Invalid();
        return parsed;
    }

    private static string Text(JsonElement parent, string field)
    {
        var value = parent.GetProperty(field);
        return value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 and <= 256 } text &&
            !text.Any(char.IsControl) ? text : throw Invalid();
    }

    private static byte[] Decode(string piece)
    {
        if (piece.Length == 0 || piece.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')))
            throw Invalid();
        try
        {
            var bytes = Convert.FromBase64String(piece.Replace('-', '+').Replace('_', '/') + new string('=', (4 - piece.Length % 4) % 4));
            if (Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_') != piece) throw Invalid();
            return bytes;
        }
        catch (FormatException) { throw Invalid(); }
    }

    private static bool Hex(string? text, bool lower) => text is { Length: 64 } &&
        text.All(c => c is >= '0' and <= '9' || (lower ? c is >= 'a' and <= 'f' : c is >= 'A' and <= 'F'));

    private static bool ValidIdentifier(string? value) => value is { Length: > 0 and <= 128 } &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    private static bool ValidUlid(string? value) => value is { Length: 26 } && value[0] is >= '0' and <= '7' &&
        (value.All(c => "0123456789ABCDEFGHJKMNPQRSTVWXYZ".Contains(c)) ||
         value.All(c => "0123456789abcdefghjkmnpqrstvwxyz".Contains(c)));

    private static bool ValidGuid(string? value) => Guid.TryParseExact(value, "D", out var parsed) && parsed != Guid.Empty;

    private static CryptographicException Invalid() =>
        new("The branch adjustment receipt is invalid, expired or outside the current authorized pending operation.");
}

/// <summary>ScopeRevision records the durable staging revision, not the current server revision.</summary>
public sealed record BranchAdjustmentAcceptanceExpectation(Guid DatabaseInstanceId, string BranchId,
    string StockLocationId, string ServerProductBatchId, string IdempotencyKey, string LocalId,
    string OriginalPayloadSha256, string ScopeRevision, DateTimeOffset StagedAt);

public sealed record BranchAdjustmentAcceptanceIdentity(string AcceptanceId, string ServerId);

public sealed record VerifiedBranchAdjustmentAcceptance(BranchAdjustmentAcceptanceIdentity Identity, string TenantId,
    string UserId, string ActivationId, string DeviceId, Guid DatabaseInstanceId, string BranchId,
    string StockLocationId, string ServerProductBatchId, string IdempotencyKey, string LocalId,
    string OriginalPayloadSha256, string ScopeRevision, DateTimeOffset IssuedAt, DateTimeOffset ExpiresAt);
