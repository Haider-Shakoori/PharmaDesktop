using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BusinessOS.Pharmacy.Domain.Licensing;
using Microsoft.Extensions.Options;
using NSec.Cryptography;

namespace BusinessOS.Pharmacy.Licensing;

public sealed record SignedRefreshRecoveryEvidence(
    EntitlementSnapshot ReplacementEntitlement,
    long DenialRevision,
    long AuthorityRevision,
    DateTimeOffset IssuedAt,
    DateTimeOffset ExpiresAt);

/// <summary>
/// Unregistered proof verifier for the candidate PHP recovery contract.
/// Successful verification never changes files, installs a lease or clears a
/// denial. A future caller must commit the exact verified transition atomically.
/// </summary>
public sealed class SignedRefreshRecoveryVerifier(
    IOptions<LicenseApiOptions> options,
    ISignedLeaseVerifier leaseVerifier,
    SignedRefreshDenialVerifier denialVerifier)
{
    private static readonly HashSet<string> ExpectedClaims = new(StringComparer.Ordinal)
    {
        "v", "purpose", "platform", "tenant_id", "subscription_id", "license_id",
        "activation_id", "device_id", "denied_license_version", "replacement_license_version",
        "denied_lease_sha256", "denial_sha256", "replacement_lease_sha256",
        "denial_revision", "authority_revision", "issued_at", "expires_at",
    };

    public SignedRefreshRecoveryEvidence Verify(
        string token,
        string replacementLease,
        ActivationState cached,
        PersistedRefreshDenial retained,
        string installationDeviceId,
        DateTimeOffset trustedNow)
    {
        ArgumentNullException.ThrowIfNull(cached);
        ArgumentNullException.ThrowIfNull(retained);
        if (string.IsNullOrWhiteSpace(token) || token.Length > 8192 ||
            string.IsNullOrWhiteSpace(replacementLease) || replacementLease.Length > 32768 ||
            trustedNow < cached.LastTrustedLocalTime || trustedNow < cached.LastServerTime ||
            trustedNow < retained.LastTrustedCheckAt || retained.LastTrustedCheckAt < retained.FirstVerifiedAt)
        {
            throw InvalidEvidence();
        }

        try
        {
            using var document = VerifySignature(token);
            var claims = document.RootElement;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            if (claims.ValueKind != JsonValueKind.Object ||
                claims.EnumerateObject().Any(property => !ExpectedClaims.Contains(property.Name) || !seen.Add(property.Name)) ||
                seen.Count != ExpectedClaims.Count || Integer(claims, "v") != 1 ||
                ReadText(claims, "purpose") != "desktop_refresh_recovery" || ReadText(claims, "platform") != "windows")
            {
                throw InvalidEvidence();
            }

            // The denied token may have expired after its protected first
            // observation; reverify that historical observation and exact bytes.
            var denial = denialVerifier.Verify(retained.SignedToken, cached, installationDeviceId, retained.FirstVerifiedAt);
            var prior = leaseVerifier.Verify(cached.LeaseToken);
            var next = leaseVerifier.Verify(replacementLease);
            if (!MatchesScope(claims, prior) || !MatchesScope(claims, next) ||
                !MatchesDigest(claims, "denied_lease_sha256", cached.LeaseToken) ||
                !MatchesDigest(claims, "denial_sha256", retained.SignedToken) ||
                !MatchesDigest(claims, "replacement_lease_sha256", replacementLease) ||
                ReadText(claims, "denied_lease_sha256") == ReadText(claims, "replacement_lease_sha256") ||
                prior.LicenseVersion <= 0 || next.LicenseVersion < prior.LicenseVersion ||
                Integer(claims, "denied_license_version") != prior.LicenseVersion ||
                Integer(claims, "replacement_license_version") != next.LicenseVersion ||
                Integer(claims, "denial_revision") != denial.AuthorityRevision)
            {
                throw InvalidEvidence();
            }

            var authorityRevision = Integer(claims, "authority_revision");
            var issuedEpoch = Integer(claims, "issued_at");
            var expiresEpoch = Integer(claims, "expires_at");
            var issued = DateTimeOffset.FromUnixTimeSeconds(issuedEpoch);
            var expires = DateTimeOffset.FromUnixTimeSeconds(expiresEpoch);
            if (authorityRevision <= denial.AuthorityRevision || next.IssuedAt <= denial.IssuedAt ||
                next.IssuedAt > issued || issued > trustedNow || expires <= trustedNow ||
                !next.IsOfflineLeaseValidAt(trustedNow) ||
                expiresEpoch != Math.Min(issuedEpoch + 900, next.ExpiresAt.ToUnixTimeSeconds()))
            {
                throw InvalidEvidence();
            }

            return new SignedRefreshRecoveryEvidence(next, denial.AuthorityRevision, authorityRevision, issued, expires);
        }
        catch (Exception error) when (error is FormatException or JsonException or ArgumentException or InvalidOperationException or OverflowException)
        {
            throw new CryptographicException("Invalid signed desktop refresh recovery evidence.", error);
        }
    }

    private JsonDocument VerifySignature(string token)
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
        if (signature.Length != algorithm.SignatureSize || configuredKey.Length != algorithm.PublicKeySize ||
            !algorithm.Verify(PublicKey.Import(algorithm, configuredKey, KeyBlobFormat.RawPublicKey), payload, signature))
        {
            throw InvalidEvidence();
        }

        return JsonDocument.Parse(payload, new JsonDocumentOptions { MaxDepth = 2 });
    }

    private static bool MatchesScope(JsonElement claims, EntitlementSnapshot lease) =>
        MatchesId(claims, "tenant_id", lease.TenantId) &&
        MatchesId(claims, "subscription_id", lease.SubscriptionId) &&
        MatchesId(claims, "license_id", lease.LicenseId) &&
        MatchesId(claims, "activation_id", lease.ActivationId) &&
        MatchesId(claims, "device_id", lease.DeviceId);

    private static bool MatchesId(JsonElement claims, string name, string expected) =>
        expected.Length is > 0 and <= 128 && expected.All(character => character is >= '!' and <= '~') &&
        ReadText(claims, name) == expected;

    private static bool MatchesDigest(JsonElement claims, string name, string token)
    {
        var hex = ReadText(claims, name);
        return hex.Length == 64 && hex.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f') &&
            CryptographicOperations.FixedTimeEquals(
                SHA256.HashData(Encoding.UTF8.GetBytes(token)),
                Convert.FromHexString(hex));
    }

    private static string ReadText(JsonElement claims, string name) =>
        claims.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String &&
        value.GetString() is { Length: > 0 and <= 128 } text && !string.IsNullOrWhiteSpace(text)
            ? text
            : throw InvalidEvidence();

    private static long Integer(JsonElement claims, string name) =>
        claims.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number)
            ? number
            : throw InvalidEvidence();

    private static byte[] DecodeCanonicalBase64Url(string part)
    {
        if (part.Length == 0 || part.Any(character => character is not (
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
        return part == canonical ? bytes : throw InvalidEvidence();
    }

    private static CryptographicException InvalidEvidence() => new("Invalid signed desktop refresh recovery evidence.");
}
