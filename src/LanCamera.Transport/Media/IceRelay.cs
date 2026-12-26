using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace LanCamera.Transport;

/// <summary>
/// Way in for WebRTC connections of the browser control that runs inside this app (v0.1.9). A phone that does not tell
/// its address can only be reached after it has sent something itself, and Windows lets that in for this app's port but
/// not for the browser control. So the phone sends to the port of <see cref="MediaSocket"/>, and the datagrams are passed
/// on to the browser control on the same PC and back. Only connections announced with <see cref="Add"/> are served: the
/// first datagram must be a STUN request that names the ICE user of the announced side. The contents stay encrypted
/// between the two browsers.
/// </summary>
public sealed class IceRelay : IDisposable
{
    private const int MaxRoutes = 32, MaxPathsPerRoute = 8;
    private static readonly TimeSpan Idle = TimeSpan.FromSeconds(60);
    private readonly MediaSocket _outside;
    private readonly ConcurrentDictionary<string, Route> _routes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<SocketAddress, Path> _paths = new();
    private readonly Timer _sweep;
    private volatile bool _disposed;

    public IceRelay(MediaSocket outside)
    {
        ArgumentNullException.ThrowIfNull(outside);
        _outside = outside;
        _sweep = new Timer(_ => Sweep(), null, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10));
        outside.Foreign = Take;
    }

    public int Port => _outside.LocalEndPoint.Port;
    public int Paths => _paths.Count;

    /// <summary>Announces one connection: requests naming <paramref name="user"/> go to <paramref name="browser"/>, which must be on this PC.</summary>
    public bool Add(string owner, string user, IPEndPoint browser)
    {
        ArgumentNullException.ThrowIfNull(browser);
        if (_disposed || user is not { Length: >= 4 and <= 256 } || !user.All(c => char.IsAsciiLetterOrDigit(c) || c is '+' or '/')) return false;
        if (browser.AddressFamily != AddressFamily.InterNetwork || browser.Port < 1024 || !IsHere(browser.Address)) return false;
        if (_routes.Count >= MaxRoutes) return false;
        return _routes.TryAdd(user, new Route(owner, browser));
    }

    public void Remove(string owner)
    {
        foreach (var (user, route) in _routes)
            if (route.Owner == owner && _routes.TryRemove(user, out _)) End(p => p.Route == route);
    }

    private static bool IsHere(IPAddress address) => IPAddress.IsLoopback(address) ||
        NetworkInterface.GetAllNetworkInterfaces().Any(n => n.GetIPProperties().UnicastAddresses.Any(a => a.Address.Equals(address)));

    /// <summary>On the receive thread. False: not ours.</summary>
    private bool Take(ReadOnlySpan<byte> datagram, SocketAddress from)
    {
        _paths.TryGetValue(from, out var path);
        if (UserOf(datagram) is { } user && _routes.TryGetValue(user, out var route) && path?.Route != route)
        {
            if (path is not null) End(p => p == path);
            path = null;
            if (_disposed || _paths.Values.Count(p => p.Route == route) >= MaxPathsPerRoute) return true;
            var phone = new SocketAddress(from.Family, from.Size);
            from.Buffer.Span[..from.Size].CopyTo(phone.Buffer.Span);
            try { path = new Path(this, route, phone); }
            catch (SocketException) { return true; }
            _paths[phone] = path;
        }
        if (path is null) return false;
        path.ToBrowser(datagram);
        return true;
    }

    /// <summary>The ICE user a STUN binding request is meant for: the part of USERNAME before the colon. Null for anything else.</summary>
    internal static string? UserOf(ReadOnlySpan<byte> d)
    {
        if (d.Length < 24 || BinaryPrimitives.ReadUInt16BigEndian(d) != 0x0001 || BinaryPrimitives.ReadUInt32BigEndian(d[4..]) != 0x2112A442) return null;
        if (BinaryPrimitives.ReadUInt16BigEndian(d[2..]) != d.Length - 20) return null;
        for (var at = 20; at + 4 <= d.Length;)
        {
            var (type, length) = (BinaryPrimitives.ReadUInt16BigEndian(d[at..]), BinaryPrimitives.ReadUInt16BigEndian(d[(at + 2)..]));
            if (at + 4 + length > d.Length) return null;
            if (type == 0x0006)
            {
                var name = d.Slice(at + 4, length);
                var colon = name.IndexOf((byte)':');
                return colon is > 0 and <= 256 ? Encoding.ASCII.GetString(name[..colon]) : null;
            }
            at += 4 + ((length + 3) & ~3);
        }
        return null;
    }

    private void End(Func<Path, bool> which)
    {
        foreach (var (phone, path) in _paths)
            if (which(path) && _paths.TryRemove(new KeyValuePair<SocketAddress, Path>(phone, path))) path.Dispose();
    }

    private void Sweep()
    {
        var now = Environment.TickCount64;
        End(p => now - p.LastUsed > Idle.TotalMilliseconds);
        // An announcement nobody came for; one in use is removed by its owner.
        foreach (var (user, route) in _routes)
            if (now - route.Since > Idle.TotalMilliseconds * 2 && !_paths.Values.Any(p => p.Route == route)) _routes.TryRemove(user, out _);
    }

    public void Dispose()
    {
        _disposed = true;
        _outside.Foreign = null;
        _sweep.Dispose();
        _routes.Clear();
        End(_ => true);
    }

    private sealed class Route(string owner, IPEndPoint browser)
    {
        public string Owner { get; } = owner;
        public IPEndPoint Browser { get; } = browser;
        public long Since { get; } = Environment.TickCount64;
    }

    /// <summary>One address of a phone; the browser control sees it as a socket of its own on this PC.</summary>
    private sealed class Path : IDisposable
    {
        private readonly Socket _inside = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        private long _lastUsed = Environment.TickCount64;

        public Path(IceRelay owner, Route route, SocketAddress phone)
        {
            Route = route;
            try
            {
                _inside.ReceiveBufferSize = _inside.SendBufferSize = 1024 * 1024;
                _inside.Connect(route.Browser); // takes nothing from anybody else
            }
            catch (SocketException) { _inside.Dispose(); throw; }
            _ = Task.Run(async () =>
            {
                var buffer = new byte[2048];
                while (true)
                {
                    try
                    {
                        var n = await _inside.ReceiveAsync(buffer.AsMemory(), SocketFlags.None).ConfigureAwait(false);
                        owner._outside.SendForeign(buffer.AsSpan(0, n).ToArray(), phone);
                    }
                    catch (ObjectDisposedException) { return; }
                    catch (SocketException ex) when (ex.SocketErrorCode is SocketError.ConnectionReset or SocketError.MessageSize)
                    {
                        await Task.Delay(5).ConfigureAwait(false); // the browser control closed its port; swept soon
                    }
                    catch (SocketException) { return; }
                }
            });
        }

        public Route Route { get; }
        public long LastUsed => Interlocked.Read(ref _lastUsed);

        public void ToBrowser(ReadOnlySpan<byte> datagram)
        {
            Interlocked.Exchange(ref _lastUsed, Environment.TickCount64);
            try { _inside.Send(datagram, SocketFlags.None); }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { }
        }

        public void Dispose() => _inside.Dispose();
    }
}
