using System.Net;
using System.Net.Sockets;

namespace LanCamera.Transport.Tests;

internal sealed class Device : IAsyncDisposable
{
    public Device(string name)
    {
        Identity = DeviceIdentity.Create(name);
        Trust = new TrustStore();
    }

    public DeviceIdentity Identity { get; }

    public TrustStore Trust { get; }

    public ControlListener? Listener { get; private set; }

    public IPEndPoint EndPoint => Listener!.LocalEndPoint;

    public ControlListener Listen(bool loopbackOnly = true)
    {
        Listener = new ControlListener(Identity, Trust, new ControlListenerOptions { BindAddress = IPAddress.Loopback, LoopbackOnly = loopbackOnly });
        Listener.Start();
        return Listener;
    }

    public async ValueTask DisposeAsync()
    {
        if (Listener is not null)
        {
            await Listener.DisposeAsync();
        }
        Identity.Dispose();
    }
}

internal static class TestUtil
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    public static CancellationToken Token => new CancellationTokenSource(Timeout).Token;

    /// <summary>Pairs client with server (server shows the PIN). Server grants All, client grants All.</summary>
    public static async Task PairAsync(Device server, Device client)
    {
        var window = server.Listener!.Pairing.Open(TimeSpan.FromSeconds(30), PeerPermissions.All);
        await ControlConnector.PairAsync(server.EndPoint, client.Identity, client.Trust, window.Pin, PeerPermissions.All, Token);
    }

    public static string WrongPin(string pin) => ((int.Parse(pin, System.Globalization.CultureInfo.InvariantCulture) + 1) % 1_000_000).ToString("D6", System.Globalization.CultureInfo.InvariantCulture);

    public static async Task<T> WithTimeout<T>(Task<T> task, TimeSpan? timeout = null) => await task.WaitAsync(timeout ?? Timeout);

    public static async Task WithTimeout(Task task, TimeSpan? timeout = null) => await task.WaitAsync(timeout ?? Timeout);

    public static IPEndPoint Loopback0 => new(IPAddress.Loopback, 0);
}

/// <summary>Plain TCP relay that can be frozen (stops forwarding without closing either socket).</summary>
internal sealed class FreezableTcpProxy : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly IPEndPoint _target;
    private readonly CancellationTokenSource _cts = new();
    private readonly List<TcpClient> _clients = [];
    private volatile bool _frozen;

    public FreezableTcpProxy(IPEndPoint target)
    {
        _target = target;
        _listener.Start();
        _ = AcceptAsync();
    }

    public IPEndPoint EndPoint => (IPEndPoint)_listener.LocalEndpoint;

    public void Freeze() => _frozen = true;

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync();
        _listener.Stop();
        lock (_clients)
        {
            foreach (var c in _clients)
            {
                c.Dispose();
            }
        }
        _cts.Dispose();
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                var inbound = await _listener.AcceptTcpClientAsync(_cts.Token);
                var outbound = new TcpClient();
                await outbound.ConnectAsync(_target, _cts.Token);
                lock (_clients)
                {
                    _clients.Add(inbound);
                    _clients.Add(outbound);
                }
                _ = PumpAsync(inbound.GetStream(), outbound.GetStream());
                _ = PumpAsync(outbound.GetStream(), inbound.GetStream());
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
        {
        }
    }

    private async Task PumpAsync(NetworkStream from, NetworkStream to)
    {
        var buffer = new byte[16384];
        try
        {
            while (true)
            {
                var n = await from.ReadAsync(buffer, _cts.Token);
                if (n == 0)
                {
                    return;
                }
                if (_frozen)
                {
                    continue; // swallow: the link is "dead" but nobody sees a close
                }
                await to.WriteAsync(buffer.AsMemory(0, n), _cts.Token);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
        {
        }
    }
}
