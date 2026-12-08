using System.Security.Cryptography;
using BusinessOS.Pharmacy.Licensing;
using Xunit;

namespace BusinessOS.Pharmacy.UnitTests.Licensing;

public sealed class WindowsInstallerPublisherVerifierTests
{
    [Fact]
    public void PublisherPinMustBeCanonicalSha256()
    {
        Assert.True(WindowsInstallerPublisherVerifier.IsValidPin(new string('a', 64)));
        Assert.False(WindowsInstallerPublisherVerifier.IsValidPin(null));
        Assert.False(WindowsInstallerPublisherVerifier.IsValidPin(new string('a', 40)));
        Assert.False(WindowsInstallerPublisherVerifier.IsValidPin(new string('A', 64)));
        Assert.False(WindowsInstallerPublisherVerifier.IsValidPin(new string('a', 64) + "\n"));
    }

    [Fact]
    public async Task WindowsRejectsUnsignedArtifactWithoutExecutingIt()
    {
        if (!OperatingSystem.IsWindows()) return;
        var folder = Path.Combine(Path.GetTempPath(), "darmaltoon-publisher-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var path = Path.Combine(folder, "darmaltoon-fixture.exe");
            await File.WriteAllTextAsync(path, "unsigned synthetic bytes");
            await using var artifact = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            await Assert.ThrowsAsync<CryptographicException>(() =>
                WindowsInstallerPublisherVerifier.VerifyAsync(artifact, new string('a', 64)));
        }
        finally { Directory.Delete(folder, recursive: true); }
    }
}
