using System.Text.Json;
using BusinessOS.Pharmacy.Licensing;
using Xunit;

namespace BusinessOS.Pharmacy.UnitTests;

public sealed class NativeOperatingPolicyTests
{
    private static Dictionary<string, object> Policy(string desktop, string mobile) => new()
    {
        ["schema_version"] = 2,
        ["desktop"] = true,
        ["mobile"] = true,
        ["desktop_cloud_sync"] = desktop == "hybrid",
        ["desktop_mode"] = desktop,
        ["mobile_mode"] = mobile,
        ["offline_verification_seconds"] = 86400,
        ["max_lan_terminals"] = 0
    };

    [Fact]
    public void AllModeCombinationsKeepDesktopAndMobileCapabilitiesSeparate()
    {
        foreach (var desktop in new[] { "standalone_offline", "online_only", "hybrid" })
        foreach (var mobile in new[] { "standalone_offline", "online_only", "hybrid" })
        {
            var policy = NativeOperatingPolicy.FromVerifiedClaims(JsonSerializer.SerializeToElement(Policy(desktop, mobile)));
            Assert.Equal(desktop != "online_only", NativeOperatingPolicy.AllowsLocalTransactions(policy.Desktop));
            Assert.Equal(mobile != "standalone_offline", NativeOperatingPolicy.AllowsCloudOperations(policy.Mobile));
            Assert.Equal(mobile == "hybrid", NativeOperatingPolicy.AllowsSynchronization(policy.Mobile));
        }
    }

    [Theory]
    [InlineData("schema_version", 1)]
    [InlineData("desktop_mode", "unknown")]
    [InlineData("mobile_mode", "disabled")]
    [InlineData("desktop_cloud_sync", true)]
    [InlineData("max_lan_terminals", 1)]
    [InlineData("offline_verification_seconds", 0)]
    public void InvalidPolicyFailsClosed(string field, object value)
    {
        var claims = Policy("online_only", "hybrid");
        claims[field] = value;
        Assert.Throws<FormatException>(() => NativeOperatingPolicy.FromVerifiedClaims(JsonSerializer.SerializeToElement(claims)));
    }
}
