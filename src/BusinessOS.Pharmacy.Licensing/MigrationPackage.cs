using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Encodings.Web;
using System.Text.RegularExpressions;
using NSec.Cryptography;

namespace BusinessOS.Pharmacy.Licensing;

/// <summary>Local envelope writer, not upload or migration authorization.
/// Only use independently approved scope and recipient trust material.</summary>
public static class MigrationPackage
{
    public const int MaxSourceBytes = 32 * 1024 * 1024;
    private const string Domain = "darmaltoon.migration-package.v1";

    public static byte[] Seal(ReadOnlySpan<byte> source, string expectedSourceDigest,
        string scope, ReadOnlySpan<byte> recipientPublicKey, string approvedRecipientDigest)
    {
        if (source.Length is < 1 or > MaxSourceBytes || recipientPublicKey.Length != 32 ||
            !IsDigest(scope) || !IsDigest(expectedSourceDigest) || !IsDigest(approvedRecipientDigest) ||
            Convert.ToHexStringLower(SHA256.HashData(source)) != expectedSourceDigest ||
            Convert.ToHexStringLower(SHA256.HashData(recipientPublicKey)) != approvedRecipientDigest)
            throw new CryptographicException("Invalid migration package scope or recipient.");

        var exchange = KeyAgreementAlgorithm.X25519;
        using var ephemeral = new Key(exchange);
        var remote = PublicKey.Import(exchange, recipientPublicKey, KeyBlobFormat.RawPublicKey);
        using var shared = exchange.Agree(ephemeral, remote)
            ?? throw new CryptographicException("Invalid migration recipient key.");
        var salt = RandomNumberGenerator.GetBytes(32);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var publicText = Convert.ToBase64String(ephemeral.PublicKey.Export(KeyBlobFormat.RawPublicKey));
        var saltText = Convert.ToBase64String(salt);
        var nonceText = Convert.ToBase64String(nonce);
        var aad = Encoding.UTF8.GetBytes(string.Join("\n", new[] {
            Domain, scope, expectedSourceDigest, source.Length.ToString(CultureInfo.InvariantCulture),
            approvedRecipientDigest, publicText, saltText, nonceText,
        }));
        var key = KeyDerivationAlgorithm.HkdfSha256.DeriveBytes(shared, salt, Encoding.UTF8.GetBytes(Domain), 32);
        try
        {
            var ciphertext = new byte[source.Length];
            var tag = new byte[16];
            using var cipher = new AesGcm(key, tag.Length);
            cipher.Encrypt(nonce, source, ciphertext, tag, aad);
            return JsonSerializer.SerializeToUtf8Bytes(new
            {
                format = Domain,
                scope,
                source_sha256 = expectedSourceDigest,
                size = source.Length,
                recipient_sha256 = approvedRecipientDigest,
                ephemeral = publicText,
                salt = saltText,
                nonce = nonceText,
                ciphertext = Convert.ToBase64String(ciphertext),
                tag = Convert.ToBase64String(tag),
            }, new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    private static bool IsDigest(string value) => Regex.IsMatch(value, @"\A[0-9a-f]{64}\z");
}
