using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using BusinessOS.Pharmacy.Licensing;

namespace BusinessOS.Pharmacy.LocalServer.Standalone;

internal static class StandaloneLanScope
{
    internal static bool Allows(StandaloneEntitlement? startup, StandaloneEntitlement? current) =>
        startup is { DatabaseId: not null, SetupConfirmation: not null, MaxLanTerminals: > 0 } &&
        current is { DatabaseId: not null, SetupConfirmation: not null, MaxLanTerminals: > 0 } &&
        current.Status is "active" or "trial" &&
        startup.TenantId == current.TenantId && startup.SubscriptionId == current.SubscriptionId &&
        startup.LicenseId == current.LicenseId && startup.LicenseVersion == current.LicenseVersion &&
        startup.ActivationId == current.ActivationId && startup.DeviceId == current.DeviceId &&
        startup.DatabaseId == current.DatabaseId && startup.AllocationId == current.AllocationId &&
        !string.IsNullOrWhiteSpace(current.AllocationId) && current.Revision == startup.Revision;

    internal static bool TryBind(string value, out IPAddress address)
    {
        if (IPAddress.TryParse(value, out var parsed) && IsExplicitAddress(parsed) &&
            (IPAddress.IsLoopback(parsed) || LocalPrivatePrefixes(parsed).Any()))
        {
            address = parsed;
            return true;
        }
        address = IPAddress.None;
        return false;
    }

    internal static bool IsExplicitAddress(IPAddress address) =>
        address.AddressFamily == AddressFamily.InterNetwork &&
        (address.Equals(IPAddress.Loopback) || IsPrivate(address));

    internal static bool IsLocalControlPlane(IPAddress? destination, IPAddress? peer) =>
        destination?.Equals(IPAddress.Loopback) == true && peer?.Equals(IPAddress.Loopback) == true;

    internal static bool AllowsPeer(IPAddress address, IPAddress? peer)
    {
        if (peer is null || peer.AddressFamily != AddressFamily.InterNetwork) return false;
        if (IPAddress.IsLoopback(address)) return IPAddress.IsLoopback(peer);
        return IsPrivate(address) && IsPrivate(peer) &&
            LocalPrivatePrefixes(address).Any(prefix => IsSameSubnet(address, peer, prefix));
    }

    internal static bool IsSameSubnet(IPAddress address, IPAddress peer, int prefixLength)
    {
        // Avoid accepting extremely broad/private-tunnel networks as a local LAN.
        if (prefixLength is < 16 or > 30 || !IsPrivate(address) || !IsPrivate(peer)) return false;
        var left = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(address.GetAddressBytes());
        var right = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(peer.GetAddressBytes());
        var mask = uint.MaxValue << (32 - prefixLength);
        return (left & mask) == (right & mask);
    }

    private static bool IsPrivate(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork) return false;
        var bytes = address.GetAddressBytes();
        return bytes[0] == 10 || bytes[0] == 172 && bytes[1] is >= 16 and <= 31 ||
            bytes[0] == 192 && bytes[1] == 168;
    }

    private static IEnumerable<int> LocalPrivatePrefixes(IPAddress address) =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Where(i => i.OperationalStatus == OperationalStatus.Up &&
                i.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211 or NetworkInterfaceType.GigabitEthernet)
            .SelectMany(i => i.GetIPProperties().UnicastAddresses)
            .Where(i => i.Address.Equals(address) && i.PrefixLength is >= 16 and <= 30)
            .Select(i => i.PrefixLength);
}
