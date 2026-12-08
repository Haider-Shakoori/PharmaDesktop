using System.Security.Cryptography;
using System.Text;
using BusinessOS.Pharmacy.Licensing;
using NSec.Cryptography;
using Xunit;

namespace BusinessOS.Pharmacy.UnitTests.Licensing;

public sealed class WindowsInstallerHandoffTests
{
    [Fact]
    public async Task UnsignedInstallerNeverProducesHandoffOrAcceptedState()
    {
        if (!OperatingSystem.IsWindows()) return;
        var folder = Path.Combine(Path.GetTempPath(), "darmaltoon-handoff-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            const string name = "darmaltoon-2.0.5.exe";
            var bytes = Encoding.UTF8.GetBytes("demo");
            var path = Path.Combine(folder, name);
            await File.WriteAllBytesAsync(path, bytes);
            var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            var json = "{\"schema_version\":1,\"product\":\"darmaltoon\",\"platform\":\"windows\",\"channel\":\"stable\",\"version\":\"2.0.5\",\"file_name\":\"" + name +
                "\",\"byte_size\":4,\"sha256\":\"" + hash + "\",\"download_url\":\"https://downloads.darmaltoon.com/releases/windows/stable/" + name + "\"}";
            var algorithm = SignatureAlgorithm.Ed25519;
            using var key = new Key(algorithm);
            var verifier = new SignedReleaseArtifactVerifier(Convert.ToBase64String(key.PublicKey.Export(KeyBlobFormat.RawPublicKey)));
            var stateRoot = Path.Combine(folder, "state");
            var stagingRoot = Path.Combine(folder, "staging");
            var handoff = new WindowsInstallerHandoff(verifier, new WindowsReleaseVerificationState(stateRoot, verifier));
            var manifest = Encoding.UTF8.GetBytes(json);
            var signature = algorithm.Sign(key, Encoding.UTF8.GetBytes("darmaltoon:release-manifest:v1\0" + json));
            await using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            await Assert.ThrowsAsync<CryptographicException>(() => handoff.PrepareAsync(
                manifest, signature, source, "stable", "2.0.5", "2.0.4", new string('a', 64), stagingRoot));
            Assert.False(Directory.Exists(stateRoot));
            Assert.Empty(Directory.EnumerateFileSystemEntries(stagingRoot));
            Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
        }
        finally { Directory.Delete(folder, recursive: true); }
    }
}
