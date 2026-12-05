using System.Security.Cryptography;
using System.Text.Json;
using BusinessOS.Pharmacy.Domain.Licensing;
using NSec.Cryptography;

namespace BusinessOS.Pharmacy.LocalServer.Security;

/// <summary>Separate, short-lived proof for the unregistered expired LAN read path.</summary>
internal sealed class ExpiredLanReadGrantVerifier(string publicKey)
{
    internal const string Purpose = "lan_expired_read";
    private static readonly HashSet<string> Fields = new(StringComparer.Ordinal)
    {
        "v", "purpose", "tenant_id", "subscription_id", "license_id", "license_version", "activation_id",
        "device_id", "server_id", "terminal_id", "user_id", "role", "permission", "issued_at", "expires_at",
    };

    public string? Verify(string? token, EntitlementSnapshot entitlement,
        string server, string terminal, DateTimeOffset now, out string? role)
    {
        role = null;
        if (string.IsNullOrWhiteSpace(token) || token.Length > 4096)
            return null;

        try
        {
            var parts = token.Split('.');
            if (parts.Length != 3 || parts[0] != "v1") return null;
            var body = Decode(parts[1]);
            var signature = Decode(parts[2]);
            var algorithm = SignatureAlgorithm.Ed25519;
            var key = Convert.FromBase64String(publicKey);
            if (key.Length != algorithm.PublicKeySize || signature.Length != algorithm.SignatureSize ||
                !algorithm.Verify(PublicKey.Import(algorithm, key, KeyBlobFormat.RawPublicKey), body, signature))
                return null;

            using var doc = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 2 });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            if (root.EnumerateObject().Any(field => !Fields.Contains(field.Name) || !seen.Add(field.Name)) || seen.Count != Fields.Count ||
                root.GetProperty("v").GetInt32() != 1 || Text(root, "purpose") != Purpose ||
                Text(root, "tenant_id") != entitlement.TenantId || Text(root, "subscription_id") != entitlement.SubscriptionId ||
                Text(root, "license_id") != entitlement.LicenseId || root.GetProperty("license_version").GetInt32() != entitlement.LicenseVersion ||
                Text(root, "activation_id") != entitlement.ActivationId || Text(root, "device_id") != entitlement.DeviceId ||
                Text(root, "server_id") != server || Text(root, "terminal_id") != terminal ||
                Text(root, "permission") != "reports.view")
                return null;

            var issue = DateTimeOffset.FromUnixTimeSeconds(root.GetProperty("issued_at").GetInt64());
            var expiry = DateTimeOffset.FromUnixTimeSeconds(root.GetProperty("expires_at").GetInt64());
            if (issue > now || expiry <= now || expiry <= issue || expiry - issue > TimeSpan.FromHours(24))
                return null;

            var user = Text(root, "user_id");
            var claimedRole = Text(root, "role");
            if (user is null || claimedRole is null) return null;
            role = claimedRole;
            return user;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException or ArgumentException or OverflowException or CryptographicException)
        {
            return null;
        }
    }

    internal static string Encode(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] Decode(string value)
    {
        if (value.Length == 0 || value.Any(c => c is not (>= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_')))
            throw new FormatException();
        var bytes = Convert.FromBase64String(value.Replace('-', '+').Replace('_', '/') + new string('=', (4 - value.Length % 4) % 4));
        return Encode(bytes) == value ? bytes : throw new FormatException();
    }

    private static string? Text(JsonElement root, string name)
    {
        var item = root.GetProperty(name);
        if (item.ValueKind != JsonValueKind.String) return null;
        var value = item.GetString();
        return value is { Length: > 0 and <= 128 } && value.All(c => c is >= '!' and <= '~') ? value : null;
    }
}
