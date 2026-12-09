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
        var envelope = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new
        {
            manifest = Convert.ToBase64String(manifest), signature = Convert.ToBase64String(signature)
        });
        var discovery = new WindowsReleaseDiscovery(verifier);
        var release = Assert.IsType<DiscoveredWindowsRelease>(discovery.ReadEnvelope(envelope, "1.0.0", "1.0.0"));
        Assert.Equal("2.0.0", release.Version);
        Assert.Equal(manifest, release.Manifest);
        Assert.Equal(signature, release.Signature);
        Assert.Null(discovery.ReadEnvelope(envelope, "2.0.0", "2.0.0"));
        Assert.Throws<CryptographicException>(() => discovery.ReadEnvelope(envelope, "2.0.1", "2.0.1"));
        Assert.Throws<CryptographicException>(() => new WindowsReleaseDiscovery(new SignedReleaseArtifactVerifier(publicKey, "legacy_offline"))
            .ReadEnvelope(envelope, "1.0.0", "1.0.0"));
        Assert.Throws<CryptographicException>(() => discovery.ReadEnvelope(new byte[24001], "1.0.0", "1.0.0"));
        var tampered = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new
        {
            manifest = Convert.ToBase64String(manifest), signature = Convert.ToBase64String(new byte[64])
        });
        Assert.Throws<CryptographicException>(() => discovery.ReadEnvelope(tampered, "1.0.0", "1.0.0"));
        var duplicate = Encoding.UTF8.GetBytes("{\"manifest\":\"\",\"manifest\":\"\",\"signature\":\"\"}");
        Assert.Throws<CryptographicException>(() => discovery.ReadEnvelope(duplicate, "1.0.0", "1.0.0"));
        Assert.Throws<CryptographicException>(() => new SignedReleaseArtifactVerifier(publicKey).VerifyMetadata(manifest, signature, "stable", "2.0.0", "1.0.0"));
        Assert.Throws<CryptographicException>(() => new SignedReleaseArtifactVerifier(publicKey, "legacy_offline").VerifyMetadata(manifest, signature, "stable", "2.0.0", "1.0.0"));
        Assert.Throws<CryptographicException>(() => verifier.VerifyMetadata(manifest, signature, "stable", "2.0.0", "1.0.0",
            new VerifiedReleaseIdentity("stable", "2.0.0", hash, "legacy_offline")));
        Assert.Throws<CryptographicException>(() => verifier.VerifyMetadata(manifest, signature, "stable", "2.0.0", "2.0.1"));
    }
}
