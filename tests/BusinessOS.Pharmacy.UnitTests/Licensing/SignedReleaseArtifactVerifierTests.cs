using System.Security.Cryptography;
using System.Text;
using BusinessOS.Pharmacy.Licensing;
using NSec.Cryptography;
using Xunit;

namespace BusinessOS.Pharmacy.UnitTests.Licensing;

public sealed class SignedReleaseArtifactVerifierTests
{
    [Fact]
    public async Task VerifiesSyntheticInstallerAndRejectsRollbackAndArtifactTampering()
    {
        var folder = Path.Combine(Path.GetTempPath(), "darmaltoon-release-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var name = "darmaltoon-2.0.5.exe";
        var path = Path.Combine(folder, name);
        try
        {
            var algorithm = SignatureAlgorithm.Ed25519;
            using var key = new Key(algorithm);
            var publicKey = Convert.ToBase64String(key.PublicKey.Export(KeyBlobFormat.RawPublicKey));
            var verifier = new SignedReleaseArtifactVerifier(publicKey);
            var bytes = Encoding.UTF8.GetBytes("demo");
            var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            var json = "{\"schema_version\":1,\"product\":\"darmaltoon\",\"platform\":\"windows\",\"channel\":\"stable\",\"version\":\"2.0.5\",\"file_name\":\"" + name +
                "\",\"byte_size\":4,\"sha256\":\"" + hash + "\",\"download_url\":\"https://downloads.darmaltoon.com/releases/windows/stable/" + name + "\"}";
            var manifest = Encoding.UTF8.GetBytes(json);
            var signature = algorithm.Sign(key, Encoding.UTF8.GetBytes("darmaltoon:release-manifest:v1\0" + json));
            await File.WriteAllBytesAsync(path, bytes);
            await using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var verified = await verifier.VerifyAsync(manifest, signature, file, "stable", "2.0.5", "2.0.4");
                Assert.Equal(hash, verified.Sha256);
                await Assert.ThrowsAsync<CryptographicException>(() =>
                    verifier.VerifyAsync(manifest, signature, file, "stable", "2.0.5", "2.0.6"));
                await Assert.ThrowsAsync<CryptographicException>(() =>
                    verifier.VerifyAsync(manifest, signature, file, "stable", "2.0.5", "2.0.4",
                        new VerifiedReleaseIdentity("stable", "2.0.5", new string('0', 64))));
                await Assert.ThrowsAsync<CryptographicException>(() =>
                    verifier.VerifyAsync(manifest, signature, file, "beta", "2.0.5", "2.0.4"));
            }
            await File.WriteAllTextAsync(path, "evil");
            await using var changed = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            await Assert.ThrowsAsync<CryptographicException>(() =>
                verifier.VerifyAsync(manifest, signature, changed, "stable", "2.0.5", "2.0.4"));
        }
        finally { Directory.Delete(folder, recursive: true); }
    }
}
