using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using LanCamera.Core;

namespace LanCamera.Runtime.Net;

/// <summary>Enumerates local interfaces and classifies them for path selection (Wi-Fi, Ethernet, Wi-Fi Direct).</summary>
public static class NetworkInventory
{
    public static IReadOnlyList<LocalInterface> Enumerate()
    {
        var defaultRouteIfs = DefaultRouteInterfaceIds();
        var list = new List<LocalInterface>();
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            var unicast = ni.GetIPProperties().UnicastAddresses
                .Where(a => a.Address.AddressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6 && !a.Address.IsIPv6LinkLocal)
                .ToList();
            list.Add(new LocalInterface(ni.Id, ni.Name, Classify(ni.NetworkInterfaceType, ni.Description, ni.Name), [.. unicast.Select(a => a.Address)],
                ni.OperationalStatus == OperationalStatus.Up, defaultRouteIfs.Contains(ni.Id))
            { PrefixLengths = [.. unicast.Select(a => a.PrefixLength)] });
        }
        return list;
    }

    /// <summary>Pure classification for tests.</summary>
    public static LocalLinkType Classify(NetworkInterfaceType type, string description, string name)
    {
        var d = (description + " " + name).ToLowerInvariant();
        if (type == NetworkInterfaceType.Loopback) return LocalLinkType.Loopback;
        if (d.Contains("wi-fi direct", StringComparison.Ordinal) || d.Contains("wifi direct", StringComparison.Ordinal) || d.Contains("direct virtual adapter", StringComparison.Ordinal))
            return LocalLinkType.WiFiDirect;
        if (d.Contains("hyper-v", StringComparison.Ordinal) || d.Contains("vethernet", StringComparison.Ordinal) || d.Contains("virtual", StringComparison.Ordinal) || d.Contains("vpn", StringComparison.Ordinal) || d.Contains("tap-", StringComparison.Ordinal))
            return LocalLinkType.Virtual;
        if (type == NetworkInterfaceType.Wireless80211) return LocalLinkType.WiFi;
        if (type is NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet or NetworkInterfaceType.FastEthernetT or NetworkInterfaceType.Ethernet3Megabit)
            return LocalLinkType.Ethernet;
        return LocalLinkType.Other;
    }

    private static HashSet<string> DefaultRouteInterfaceIds()
    {
        var set = new HashSet<string>();
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up) continue;
            var gw = ni.GetIPProperties().GatewayAddresses.Any(g => !g.Address.Equals(IPAddress.Any) && !g.Address.Equals(IPAddress.IPv6Any));
            if (gw) set.Add(ni.Id);
        }
        return set;
    }

    /// <summary>The link type that carries the given local address (for telling the peer how we are connected).</summary>
    public static LocalLinkType LinkTypeFor(IPAddress local)
    {
        if (IPAddress.IsLoopback(local)) return LocalLinkType.Loopback;
        foreach (var i in Enumerate())
            if (i.Addresses.Any(a => a.Equals(local))) return i.Type;
        return LocalLinkType.Other;
    }
}
