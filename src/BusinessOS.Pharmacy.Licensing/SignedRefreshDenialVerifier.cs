using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using NSec.Cryptography;

namespace BusinessOS.Pharmacy.Licensing;

public sealed record SignedRefreshDenialEvidence(
    string LeaseSha256,
    string Reason,
    long AuthorityRevision,
    DateTimeOffset IssuedAt,
    DateTimeOffset ExpiresAt);

/// <summary>
/// Unwired candidate contract for a separate signed denial purpose. Verification
/// is not persistence or enforcement; authority revision must be reconciled
/// with protected state by a future consumer.
/// </summary>
public sealed class SignedRefreshDenialVerifier(
    IOptions<LicenseApiOptions> options,
    ISignedLeaseVerifier leaseVerifier)
{
    private const string Purpose = "desktop_refresh_denial";

    private static readonly HashSet<string> ExpectedClaims = new(StringComparer.Ordinal)
    {
        "v", "purpose", "platform", "tenant_id", "subscription_id", "license_id",
        "license_version", "activation_id", "device_id", "lease_sha256", "reason",
        "authority_revision", "issued_at", "expires_at",
    };

    public SignedRefreshDenialEvidence Verify(
        string token,
        ActivationState cached,
        string installationDeviceId,
        DateTimeOffset trustedNow)
    {
        ArgumentNullException.ThrowIfNull(cached);

        if (string.IsNullOrWhiteSpace(token) || token.Length > 8192 ||
            string.IsNullOrWhiteSpace(installationDeviceId) || string.IsNullOrWhiteSpace(cached.LeaseToken) ||
            !string.Equals(cached.DeviceId, installationDeviceId, StringComparison.Ordinal))
        {
            throw InvalidEvidence();
        }

        try
        {
            var parts = token.Split('.');
            if (parts.Length != 3 || parts[0] != "v1")
            {
                throw InvalidEvidence();
            }

            var payload = DecodeCanonicalBase64Url(parts[1]);
            var signature = DecodeCanonicalBase64Url(parts[2]);
            var configuredKey = Convert.FromBase64String(options.Value.SigningPublicKey);
            var algorithm = SignatureAlgorithm.Ed25519;
            if (signature.Length != algorithm.SignatureSize || configuredKey.Length != algorithm.PublicKeySize)
            {
                throw InvalidEvidence();
            }
            var key = PublicKey.Import(algorithm, configuredKey, KeyBlobFormat.RawPublicKey);
            if (!algorithm.Verify(key, payload, signature))
            {
                throw InvalidEvidence();
            }

            using var document = JsonDocument.Parse(payload, new JsonDocumentOptions { MaxDepth = 2 });
            var claims = document.RootElement;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            if (claims.ValueKind != JsonValueKind.Object ||
                claims.EnumerateObject().Any(property => !ExpectedClaims.Contains(property.Name) || !seen.Add(property.Name)) ||
                seen.Count != ExpectedClaims.Count ||
                ReadLong(claims, "v") != 1 || ReadString(claims, "purpose") != Purpose ||
                ReadString(claims, "platform") != "windows")
            {
                throw InvalidEvidence();
            }

            // Do not trust a cached projection: verify the original lease signature.
            // An expired cached lease may still be the exact lease being rejected.
            var lease = leaseVerifier.Verify(cached.LeaseToken);
            var leaseDigest = SHA256.HashData(Encoding.UTF8.GetBytes(cached.LeaseToken));
            var presentedDigest = ReadString(claims, "lease_sha256");
            if (presentedDigest.Length != 64 ||
                presentedDigest.Any(value => value is not (>= '0' and <= '9' or >= 'a' and <= 'f')) ||
                !CryptographicOperations.FixedTimeEquals(leaseDigest, Convert.FromHexString(presentedDigest)) ||
                !string.Equals(lease.DeviceId, installationDeviceId, StringComparison.Ordinal) ||
                ReadString(claims, "device_id") != lease.DeviceId ||
                ReadString(claims, "tenant_id") != lease.TenantId ||
                ReadString(claims, "subscription_id") != lease.SubscriptionId ||
                ReadString(claims, "license_id") != lease.LicenseId ||
                ReadString(claims, "activation_id") != lease.ActivationId ||
                ReadLong(claims, "license_version") != lease.LicenseVersion)
            {
                throw InvalidEvidence();
            }

            var reason = ReadString(claims, "reason");
            var authorityRevision = ReadLong(claims, "authority_revision");
            var issued = DateTimeOffset.FromUnixTimeSeconds(ReadLong(claims, "issued_at"));
            var expires = DateTimeOffset.FromUnixTimeSeconds(ReadLong(claims, "expires_at"));
            if (reason is not ("activation_revoked" or "license_revoked" or "subscription_inactive") ||
                authorityRevision <= 0 || issued.ToUnixTimeSeconds() <= 0 || issued < lease.IssuedAt ||
                issued.ToUnixTimeSeconds() < cached.LastServerTime.ToUnixTimeSeconds() ||
                issued > trustedNow || expires <= issued || expires - issued > TimeSpan.FromMinutes(15) ||
                trustedNow >= expires)
            {
                throw InvalidEvidence();
            }

            return new SignedRefreshDenialEvidence(presentedDigest, reason, authorityRevision, issued, expires);
        }
        catch (Exception error) when (error is FormatException or JsonException or ArgumentException or InvalidOperationException or OverflowException)
        {
            throw new CryptographicException("Invalid signed desktop refresh denial evidence.", error);
        }
    }

    private static string ReadString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String &&
        value.GetString() is { Length: > 0 and <= 128 } text && !string.IsNullOrWhiteSpace(text)
            ? text
            : throw InvalidEvidence();

    private static long ReadLong(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt64(out var result)
            ? result
            : throw InvalidEvidence();

    private static byte[] DecodeCanonicalBase64Url(string part)
    {
        if (part.Length == 0 || part.Any(value => value is not (
            >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_')))
        {
            throw InvalidEvidence();
        }

        var bytes = Convert.FromBase64String(part.Replace('-', '+').Replace('_', '/') + ((part.Length % 4) switch
        {
            2 => "==",
            3 => "=",
            _ => string.Empty,
        }));
        var canonical = Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return string.Equals(part, canonical, StringComparison.Ordinal) ? bytes : throw InvalidEvidence();
    }

    private static CryptographicException InvalidEvidence() => new("Invalid signed desktop refresh denial evidence.");
}
