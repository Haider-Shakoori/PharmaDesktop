using System.Security.Cryptography;
using System.Text;
using BusinessOS.Pharmacy.Licensing;
using NSec.Cryptography;
using Xunit;

namespace BusinessOS.Pharmacy.UnitTests;

public sealed class WindowsEditionReleaseManifestTests
{
    [Fact]
    public void SignedEditionRejectsLegacyCrossEditionAndWrongRollbackState()
    {
        var algorithm = SignatureAlgorithm.Ed25519;
        using var key = Key.Create(algorithm);
        var publicKey = Convert.ToBase64String(key.PublicKey.Export(KeyBlobFormat.RawPublicKey));
        var hash = new string('a', 64);
        var manifest = Encoding.UTF8.GetBytes("{\"schema_version\":2,\"product\":\"darmaltoon\",\"platform\":\"windows\",\"edition\":\"connected_online\"," +
            "\"channel\":\"stable\",\"version\":\"2.0.0\",\"file_name\":\"darmaltoon-connected.exe\",\"byte_size\":12,\"sha256\":\"" + hash +
            "\",\"download_url\":\"https://downloads.darmaltoon.com/releases/windows/connected_online/stable/darmaltoon-connected.exe\"}");
        var signature = algorithm.Sign(key, Encoding.UTF8.GetBytes("darmaltoon:release-manifest:v2\0").Concat(manifest).ToArray());
        var verifier = new SignedReleaseArtifactVerifier(publicKey, "connected_online");
        Assert.Equal(hash, verifier.VerifyMetadata(manifest, signature, "stable", "2.0.0", "1.0.0").Sha256);
        Assert.Throws<CryptographicException>(() => new SignedReleaseArtifactVerifier(publicKey).VerifyMetadata(manifest, signature, "stable", "2.0.0", "1.0.0"));
        Assert.Throws<CryptographicException>(() => new SignedReleaseArtifactVerifier(publicKey, "legacy_offline").VerifyMetadata(manifest, signature, "stable", "2.0.0", "1.0.0"));
        Assert.Throws<CryptographicException>(() => verifier.VerifyMetadata(manifest, signature, "stable", "2.0.0", "1.0.0",
            new VerifiedReleaseIdentity("stable", "2.0.0", hash, "legacy_offline")));
        Assert.Throws<CryptographicException>(() => verifier.VerifyMetadata(manifest, signature, "stable", "2.0.0", "2.0.1"));
    }
}
