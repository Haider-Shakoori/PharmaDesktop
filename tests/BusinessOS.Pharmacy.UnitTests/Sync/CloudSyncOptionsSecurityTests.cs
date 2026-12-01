using BusinessOS.Pharmacy.Sync;
using Xunit;

namespace BusinessOS.Pharmacy.UnitTests.Sync;

public sealed class CloudSyncOptionsSecurityTests
{
    [Fact]
    public void Clean_https_options_are_accepted()
    {
        new CloudSyncOptions("https://darmaltoon.com").Validate();
    }

    [Theory]
    [InlineData("http://darmaltoon.com")]
    [InlineData("https://user:secret@darmaltoon.com")]
    [InlineData("https://darmaltoon.com?token=secret")]
    [InlineData("https://darmaltoon.com#fragment")]
    [InlineData("https://pharmacy.darmaltoon.com")]
    [InlineData("https://pharmacy.businessos.af")]
    public void Unsafe_base_url_is_rejected(string baseUrl)
    {
        Assert.Throws<InvalidOperationException>(() =>
            new CloudSyncOptions(baseUrl).Validate());
    }

    [Theory]
    [InlineData("//attacker.example/api/v1/desktop/sync/push")]
    [InlineData("https://attacker.example/api/v1/desktop/sync/push")]
    [InlineData("/api/v1/desktop/sync/push?redirect=https://attacker.example")]
    [InlineData("/api/v1/desktop/sync/push#fragment")]
    [InlineData("/not-api/sync/push")]
    public void Unsafe_api_path_is_rejected(string pushPath)
    {
        Assert.Throws<InvalidOperationException>(() =>
            new CloudSyncOptions(
                "https://darmaltoon.com",
                PushPath: pushPath).Validate());
    }
}
