using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BusinessOS.Pharmacy.Licensing;
using NSec.Cryptography;
using Xunit;

namespace BusinessOS.Pharmacy.UnitTests.Licensing;

public sealed class MigrationPackageTests
{
    [Fact]
    public void EnvelopeDecryptsOnlyWithMatchingRecipientAndAuthenticatedHeader()
    {
        var exchange = KeyAgreementAlgorithm.X25519;
        using var recipient = new Key(exchange);
        var publicBytes = recipient.PublicKey.Export(KeyBlobFormat.RawPublicKey);
        var source = Encoding.UTF8.GetBytes("{\"synthetic\":\"fixture\"}");
        var digest = Convert.ToHexStringLower(SHA256.HashData(source));
        var fingerprint = Convert.ToHexStringLower(SHA256.HashData(publicBytes));
        var scope = new string('a', 64);
        var package = MigrationPackage.Seal(source, digest, scope, publicBytes, fingerprint);
        using var doc = JsonDocument.Parse(package);
        var value = doc.RootElement;
        string Text(string name) => value.GetProperty(name).GetString()!;
        byte[] Bytes(string name) => Convert.FromBase64String(Text(name));

        var ephemeral = PublicKey.Import(exchange, Bytes("ephemeral"), KeyBlobFormat.RawPublicKey);
        using var shared = exchange.Agree(recipient, ephemeral)!;
        var key = KeyDerivationAlgorithm.HkdfSha256.DeriveBytes(shared, Bytes("salt"),
            Encoding.UTF8.GetBytes("darmaltoon.migration-package.v1"), 32);
        try
        {
            var aad = Encoding.UTF8.GetBytes(string.Join("\n", new[] {
                Text("format"), Text("scope"), Text("source_sha256"), value.GetProperty("size").GetRawText(),
                Text("recipient_sha256"), Text("ephemeral"), Text("salt"), Text("nonce"),
            }));
            var clear = new byte[source.Length];
            using var cipher = new AesGcm(key, 16);
            cipher.Decrypt(Bytes("nonce"), Bytes("ciphertext"), Bytes("tag"), clear, aad);
            Assert.Equal(source, clear);
            aad[0] ^= 1;
            Assert.Throws<AuthenticationTagMismatchException>(() =>
                cipher.Decrypt(Bytes("nonce"), Bytes("ciphertext"), Bytes("tag"), clear, aad));
        }
        finally { CryptographicOperations.ZeroMemory(key); }

        Assert.Throws<CryptographicException>(() =>
            MigrationPackage.Seal(source, new string('b', 64), scope, publicBytes, fingerprint));
        Assert.Throws<CryptographicException>(() =>
            MigrationPackage.Seal(source, digest, scope, publicBytes, new string('b', 64)));
    }
}
