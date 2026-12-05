using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BusinessOS.Pharmacy.Domain.Licensing;
using Microsoft.Extensions.Options;
using NSec.Cryptography;

namespace BusinessOS.Pharmacy.Licensing;

public sealed record StandaloneAdminGrant(string Id, EntitlementSnapshot Lease, DateTimeOffset AuthorizationExpiresAt);

/// <summary>Verifies a narrowly scoped bootstrap grant, not an application login.</summary>
public sealed class StandaloneAdminGrantVerifier(IOptions<LicenseApiOptions> options, ISignedLeaseVerifier leases)
{
    private static readonly HashSet<string> Fields = new(StringComparer.Ordinal)
    {
        "v", "purpose", "edition", "platform", "desktop_cloud_sync", "grant_id", "tenant_id", "subscription_id",
        "license_id", "license_version", "activation_id", "device_id", "lease_sha256", "issued_at", "expires_at",
    };

    public StandaloneAdminGrant Verify(string token, string exactLease, string device, DateTimeOffset trustedNow)
    {
        try
        {
            if (exactLease is not { Length: > 0 and <= 8192 }) throw Invalid();
            var lease = leases.Verify(exactLease);
            if (!lease.IsOfflineLeaseValidAt(trustedNow) || lease.DeviceId != device || lease.LicenseVersion < 1 ||
                lease.SubscriptionState is not (SubscriptionState.Active or SubscriptionState.Trial) ||
                lease.SubscriptionExpiresAt is { } end && trustedNow >= end ||
                lease.SubscriptionState == SubscriptionState.Trial && lease.TrialExpiresAt is { } trialEnd && trustedNow >= trialEnd ||
                string.IsNullOrEmpty(token) || token.Length > 4096)
                throw Invalid();

            var parts = token.Split('.');
            if (parts.Length != 3 || parts[0] != "v1") throw Invalid();
            var body = Decode(parts[1]);
            var sig = Decode(parts[2]);
            var algorithm = SignatureAlgorithm.Ed25519;
            var key = Convert.FromBase64String(options.Value.SigningPublicKey);
            if (key.Length != algorithm.PublicKeySize || sig.Length != algorithm.SignatureSize ||
                !algorithm.Verify(PublicKey.Import(algorithm, key, KeyBlobFormat.RawPublicKey), body, sig))
                throw Invalid();

            using var document = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 2 });
            var value = document.RootElement;
            if (value.ValueKind != JsonValueKind.Object) throw Invalid();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            if (value.EnumerateObject().Any(property => !Fields.Contains(property.Name) || !seen.Add(property.Name)) ||
                seen.Count != Fields.Count || value.GetProperty("v").GetInt32() != 1 ||
                Text(value, "purpose") != "standalone_admin_bootstrap" ||
                Text(value, "edition") != "desktop_only" || Text(value, "platform") != "windows" ||
                value.GetProperty("desktop_cloud_sync").ValueKind != JsonValueKind.False ||
                Text(value, "tenant_id") != lease.TenantId || Text(value, "subscription_id") != lease.SubscriptionId ||
                Text(value, "license_id") != lease.LicenseId || value.GetProperty("license_version").GetInt32() != lease.LicenseVersion ||
                Text(value, "activation_id") != lease.ActivationId || Text(value, "device_id") != device ||
                Text(value, "lease_sha256") != Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(exactLease))))
                throw Invalid();

            var issued = DateTimeOffset.FromUnixTimeSeconds(value.GetProperty("issued_at").GetInt64());
            var expires = DateTimeOffset.FromUnixTimeSeconds(value.GetProperty("expires_at").GetInt64());
            var lastAllowed = lease.SubscriptionState == SubscriptionState.Trial ? lease.TrialExpiresAt : lease.SubscriptionExpiresAt;
            if (issued < lease.IssuedAt || issued > trustedNow || expires <= trustedNow ||
                expires > lease.ExpiresAt || expires - issued > TimeSpan.FromMinutes(10) ||
                lastAllowed is { } stop && expires > stop)
                throw Invalid();

            return new StandaloneAdminGrant(Text(value, "grant_id"), lease, expires);
        }
        catch (Exception error) when (error is JsonException or FormatException or InvalidOperationException or ArgumentException or OverflowException)
        {
            throw Invalid();
        }
    }

    private static string Text(JsonElement root, string name) =>
        root.GetProperty(name).GetString() is { Length: > 0 and <= 128 } value && value.All(c => c is >= '!' and <= '~')
            ? value : throw Invalid();

    private static byte[] Decode(string value)
    {
        if (value.Length == 0 || value.Any(c => c is not (>= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-' or '_')))
            throw Invalid();
        var data = Convert.FromBase64String(value.Replace('-', '+').Replace('_', '/') + new string('=', (4 - value.Length % 4) % 4));
        if (Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_') != value)
            throw Invalid();
        return data;
    }

    private static CryptographicException Invalid() => new("A current signed standalone administrator setup grant is required.");
}
