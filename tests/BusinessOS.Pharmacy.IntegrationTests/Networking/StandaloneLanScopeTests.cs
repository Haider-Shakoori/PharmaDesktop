using System.Net;
using BusinessOS.Pharmacy.Licensing;
using BusinessOS.Pharmacy.LocalServer.Standalone;
using Xunit;

namespace BusinessOS.Pharmacy.IntegrationTests.Networking;

public sealed class StandaloneLanScopeTests
{
    [Fact]
    public void Host_only_admits_same_signed_device_allocation_and_database_revision()
    {
        var licensed = new StandaloneEntitlement("verified-test-fixture", "tenant", "subscription", "license", 1,
            "activation", "device", 2, 100, 200, 300)
        {
            DatabaseId = Guid.NewGuid(), SetupConfirmation = "confirmed-test-fixture", AllocationId = "allocation",
            MaxLanTerminals = 2,
        };
        Assert.True(StandaloneLanScope.Allows(licensed, licensed));
        Assert.False(StandaloneLanScope.Allows(licensed, licensed with { MaxLanTerminals = 0 }));
        Assert.False(StandaloneLanScope.Allows(licensed, licensed with { TenantId = "other" }));
        Assert.False(StandaloneLanScope.Allows(licensed, licensed with { DeviceId = "other" }));
        Assert.False(StandaloneLanScope.Allows(licensed, licensed with { AllocationId = "other" }));
        Assert.False(StandaloneLanScope.Allows(licensed, licensed with { DatabaseId = Guid.NewGuid() }));
        Assert.False(StandaloneLanScope.Allows(licensed, licensed with { SetupConfirmation = null }));
        Assert.False(StandaloneLanScope.Allows(licensed, licensed with { Revision = 3 }));
        Assert.False(StandaloneLanScope.Allows(licensed, licensed with { Status = "denied" }));
    }

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("192.168.0.8", true)]
    [InlineData("0.0.0.0", false)]
    [InlineData("::", false)]
    [InlineData("100.101.1.2", false)]
    [InlineData("8.8.8.8", false)]
    public void Wildcard_and_nonprivate_bindings_remain_unavailable(string address, bool allowed) =>
        Assert.Equal(allowed, StandaloneLanScope.IsExplicitAddress(IPAddress.Parse(address)));

    [Fact]
    public void Private_peer_must_match_the_exact_subnet_and_loopback_does_not_accept_remote_peers()
    {
        var host = IPAddress.Parse("192.168.42.10");
        Assert.True(StandaloneLanScope.IsSameSubnet(host, IPAddress.Parse("192.168.42.245"), 24));
        Assert.False(StandaloneLanScope.IsSameSubnet(host, IPAddress.Parse("192.168.43.245"), 24));
        Assert.False(StandaloneLanScope.IsSameSubnet(host, IPAddress.Parse("192.168.43.245"), 8));
        Assert.True(StandaloneLanScope.AllowsPeer(IPAddress.Loopback, IPAddress.Loopback));
        Assert.False(StandaloneLanScope.AllowsPeer(IPAddress.Loopback, host));
    }
    [Theory]
    [InlineData("127.0.0.1", "127.0.0.1", true)]
    [InlineData("192.168.1.25", "127.0.0.1", false)]
    [InlineData("127.0.0.1", "192.168.1.20", false)]
    public void Owner_pairing_control_requires_both_loopback_addresses(string destination, string peer, bool expected)
    {
        Assert.Equal(expected, StandaloneLanScope.IsLocalControlPlane(IPAddress.Parse(destination), IPAddress.Parse(peer)));
    }

}
