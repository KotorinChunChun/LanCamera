using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using LanCamera.Core;

namespace LanCamera.Runtime.Net;

/// <summary>What the local side knows about the route to one remote address before connecting.</summary>
internal readonly record struct RouteInfo(LocalLinkType Link, bool SameSubnet, bool Routable, bool BreaksMeetingUplink);

/// <summary>Seam for tests: the peer link asks this for every candidate before ordering the attempts.</summary>
internal interface IRouteInspector
{
    RouteInfo Inspect(IPAddress remote);
}

/// <summary>
/// Route lookup through the OS: a UDP socket is "connected" to the remote address (this only selects the route and
/// local address, no packet is sent) and the local address is matched against <see cref="NetworkInventory"/>.
/// The inventory is cached for a few seconds; loopback never touches the OS.
/// </summary>
internal sealed class SystemRouteInspector : IRouteInspector
{
    public static readonly SystemRouteInspector Instance = new();
    private static readonly TimeSpan InventoryLifetime = TimeSpan.FromSeconds(10);

    private readonly object _gate = new();
    private IReadOnlyList<LocalInterface>? _inventory;
    private long _inventoryAt;

    public RouteInfo Inspect(IPAddress remote)
    {
        ArgumentNullException.ThrowIfNull(remote);
        if (IPAddress.IsLoopback(remote)) return new(LocalLinkType.Loopback, true, true, false);
        IPAddress? local;
        try
        {
            using var s = new Socket(remote.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
            s.Connect(new IPEndPoint(remote, 9));
            local = (s.LocalEndPoint as IPEndPoint)?.Address;
        }
        catch (SocketException)
        {
            return new(LocalLinkType.Other, false, false, false);
        }
        if (local is null) return new(LocalLinkType.Other, false, false, false);
        if (IPAddress.IsLoopback(local)) return new(LocalLinkType.Loopback, true, true, false); // one of our own addresses
        var inventory = Inventory();
        var via = inventory.FirstOrDefault(i => i.Addresses.Any(a => a.Equals(local)));
        if (via is null) return new(LocalLinkType.Other, false, true, false);
        // An existing, up Wi-Fi Direct interface means the group already runs next to whatever uplink is still up,
        // so using it does not change the meeting line. Establishing a group (later work) must pass the real capability.
        var capability = via.Type == LocalLinkType.WiFiDirect && via.IsUp ? DirectCapability.Concurrent : DirectCapability.Unknown;
        return new(via.Type, via.OnSubnet(remote), true, PathSelector.BreaksMeetingUplink(via.Type, inventory, capability));
    }

    private IReadOnlyList<LocalInterface> Inventory()
    {
        lock (_gate)
        {
            if (_inventory is null || Stopwatch.GetElapsedTime(_inventoryAt) > InventoryLifetime)
            {
                _inventory = NetworkInventory.Enumerate();
                _inventoryAt = Stopwatch.GetTimestamp();
            }
            return _inventory;
        }
    }
}
