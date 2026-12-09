using System.Text.Json;
using BusinessOS.Pharmacy.Licensing;
using Xunit;

namespace BusinessOS.Pharmacy.UnitTests;

public sealed class NativeModeSessionGuardTests
{
    [Fact]
    public void OfflineWindowsRejectsCloudAndSyncAndOtherSessionModes()
    {
        var policy = JsonSerializer.SerializeToElement(new
        {
            schema_version = 2, entitlement_version = 7,
            desktop = true, mobile = true, desktop_cloud_sync = false,
            desktop_mode = "standalone_offline", mobile_mode = "online_only",
            offline_verification_seconds = 86400, max_lan_terminals = 0,
            max_windows_devices = 1
        });
        var claims = new Dictionary<string, object>
        {
            ["policy_schema_version"] = 2, ["entitlement_version"] = 7,
            ["platform"] = "windows", ["native_mode"] = "standalone_offline"
        };
        void Require(NativeOperation operation) =>
            NativeModeSessionGuard.Require(policy, JsonSerializer.SerializeToElement(claims), "windows", operation);
        Require(NativeOperation.LicenseVerification);
        Require(NativeOperation.LocalTransaction);
        Assert.Throws<FormatException>(() => Require(NativeOperation.CloudOperation));
        Assert.Throws<FormatException>(() => Require(NativeOperation.Synchronization));
        claims["native_mode"] = "hybrid";
        Assert.Throws<FormatException>(() => Require(NativeOperation.LocalTransaction));
        claims["native_mode"] = "standalone_offline";
        claims["entitlement_version"] = 6;
        Assert.Throws<FormatException>(() => Require(NativeOperation.LocalTransaction));
        claims["entitlement_version"] = 7;
        claims["platform"] = "ios";
        Assert.Throws<FormatException>(() => Require(NativeOperation.LocalTransaction));
    }
}
