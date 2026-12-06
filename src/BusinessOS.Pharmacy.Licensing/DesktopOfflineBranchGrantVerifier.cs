using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NSec.Cryptography;

namespace BusinessOS.Pharmacy.Licensing;

/// <summary>Validates signed branch metadata. Does not itself authorize a local operation.</summary>
public sealed class DesktopOfflineBranchGrantVerifier(string signingPublicKey)
{
    public VerifiedOfflineBranchGrant Verify(
        string grantToken, string activationLease, string accessToken, DateTimeOffset trustedNow)
    {
        using var grant = VerifyEnvelope(grantToken, "desktop_branch_offline");
        using var lease = VerifyEnvelope(activationLease, "offline_lease");
        using var access = VerifyEnvelope(accessToken, "desktop_access");
        var g = grant.RootElement;
        var l = lease.RootElement;
        var s = access.RootElement;
        var now = trustedNow.ToUnixTimeSeconds();
        var issued = Time(g, "issued_at");
        var expires = Time(g, "expires_at");
        if (g.GetProperty("schema_version").GetInt32() != 1 || Text(g, "platform") != "windows" ||
            Text(l, "platform") != "windows" || now < issued || now >= expires || expires <= issued ||
            expires - issued > 900 || issued < Time(l, "issued_at") || issued < Time(s, "issued_at") ||
            expires > Time(l, "expires_at") || expires > Time(s, "expires_at") ||
            Text(g, "session_sha256") != Digest(accessToken) ||
            Text(g, "activation_lease_sha256") != Digest(activationLease))
            throw Invalid();

        foreach (var field in new[] { "tenant_id", "activation_id", "device_id" })
            if (Text(g, field) != Text(l, field) || Text(g, field) != Text(s, field))
                throw Invalid();

        var userId = s.GetProperty("user_id").GetInt64();
        var licenseVersion = l.GetProperty("license_version").GetInt32();
        var sessionVersion = s.GetProperty("session_version").GetInt32();
        if (userId < 1 || licenseVersion < 1 || sessionVersion < 1 ||
            Text(g, "user_id") != userId.ToString(CultureInfo.InvariantCulture) ||
            Text(g, "license_id") != Text(l, "license_id") ||
            Text(g, "subscription_id") != Text(l, "subscription_id") ||
            g.GetProperty("license_version").GetInt32() != licenseVersion ||
            g.GetProperty("session_version").GetInt32() != sessionVersion)
            throw Invalid();
        var result = ReadScope(g, userId, issued, expires);
        if (!result.Permissions.All(Set(s.GetProperty("permissions")).Contains))
            throw Invalid();
        return result;
    }

    // Historical adjustment corroboration only; cannot authorize a current session.
    // The live staging path already verified the original lease and access token.
    internal VerifiedOfflineBranchGrant VerifyStagedAdjustment(string grantToken, DateTimeOffset stagedAt)
    {
        using var grant = VerifyEnvelope(grantToken, "desktop_branch_offline");
        var g = grant.RootElement;
        var issued = Time(g, "issued_at");
        var expires = Time(g, "expires_at");
        if (g.GetProperty("schema_version").GetInt32() != 1 || Text(g, "platform") != "windows" ||
            stagedAt.ToUnixTimeSeconds() < issued || stagedAt.ToUnixTimeSeconds() >= expires ||
            expires <= issued || expires - issued > 900 ||
            !long.TryParse(Text(g, "user_id"), NumberStyles.None, CultureInfo.InvariantCulture, out var userId) ||
            userId < 1)
            throw Invalid();
        return ReadScope(g, userId, issued, expires);
    }

    private static VerifiedOfflineBranchGrant ReadScope(JsonElement g, long userId, long issued, long expires)
    {
        var mode = Text(g, "mode");
        var revision = Text(g, "revision");
        if (mode is not ("all" or "assigned") || revision.Length != 64 ||
            revision.Any(c => c is not (>= 'a' and <= 'f' or >= '0' and <= '9')))
            throw Invalid();

        var branches = Set(g.GetProperty("branch_ids"));
        var locationIds = Set(g.GetProperty("location_ids"));
        var permissions = Set(g.GetProperty("permissions"));
        var locations = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var row in g.GetProperty("locations").EnumerateArray())
        {
            var id = Text(row, "id");
            var branch = Text(row, "branch_id");
            if (!locationIds.Contains(id) || !branches.Contains(branch) || !locations.TryAdd(id, branch))
                throw Invalid();
        }
        if (locations.Count != locationIds.Count)
            throw Invalid();

        return new VerifiedOfflineBranchGrant(Text(g, "tenant_id"), userId, Text(g, "activation_id"),
            Text(g, "device_id"), revision, DateTimeOffset.FromUnixTimeSeconds(issued), DateTimeOffset.FromUnixTimeSeconds(expires),
            Array.AsReadOnly(branches.Order(StringComparer.Ordinal).ToArray()),
            new System.Collections.ObjectModel.ReadOnlyDictionary<string, string>(locations),
            Array.AsReadOnly(permissions.Order(StringComparer.Ordinal).ToArray()));
    }

    private JsonDocument VerifyEnvelope(string token, string purpose)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 131072) throw Invalid();
        var parts = token.Split('.');
        if (parts.Length != 3 || parts[0] != "v1") throw Invalid();
        var body = Decode(parts[1]);
        var signature = Decode(parts[2]);
        var algorithm = SignatureAlgorithm.Ed25519;
        var key = PublicKey.Import(algorithm, Convert.FromBase64String(signingPublicKey), KeyBlobFormat.RawPublicKey);
        if (signature.Length != algorithm.SignatureSize || !algorithm.Verify(key, body, signature))
            throw Invalid();
        var document = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 16 });
        try
        {
            if (document.RootElement.GetProperty("v").GetInt32() != 1 || Text(document.RootElement, "purpose") != purpose)
                throw Invalid();
            return document;
        }
        catch
        {
            document.Dispose();
            throw;
        }
    }

    private static byte[] Decode(string value)
    {
        var bytes = Convert.FromBase64String(value.Replace('-', '+').Replace('_', '/') + new string('=', (4 - value.Length % 4) % 4));
        if (Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_') != value)
            throw Invalid();
        return bytes;
    }

    private static long Time(JsonElement root, string field)
    {
        var seconds = root.GetProperty(field).GetInt64();
        return seconds is > 0 and <= 253402300799 ? seconds : throw Invalid();
    }

    private static string Text(JsonElement root, string field) => root.GetProperty(field).GetString() is { Length: > 0 and <= 256 } value
        && !value.Any(char.IsControl) ? value : throw Invalid();

    private static HashSet<string> Set(JsonElement array)
    {
        var values = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in array.EnumerateArray())
            if (item.GetString() is not { Length: > 0 and <= 256 } value || value.Any(char.IsControl) || !values.Add(value))
                throw Invalid();
        return values;
    }

    private static string Digest(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static CryptographicException Invalid() => new("The offline branch grant is invalid, expired or outside this activation scope.");
}

public sealed record VerifiedOfflineBranchGrant(
    string TenantId, long UserId, string ActivationId, string DeviceId, string Revision, DateTimeOffset IssuedAt, DateTimeOffset ExpiresAt,
    IReadOnlyList<string> BranchIds, IReadOnlyDictionary<string, string> LocationBranches, IReadOnlyList<string> Permissions);
