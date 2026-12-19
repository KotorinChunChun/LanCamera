using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;

namespace LanCamera.Transport.Tests;

public class PairingTests
{
    [Fact]
    public async Task Pairing_succeeds_then_both_sides_trust_each_other_and_connect_mutually()
    {
        await using var camera = new Device("Camera PC");
        await using var viewer = new Device("Viewer PC");
        camera.Listen();
        var window = camera.Listener!.Pairing.Open(TimeSpan.FromSeconds(30), PeerPermissions.ViewStreams | PeerPermissions.Ptz);
        Assert.Matches("^[0-9]{6}$", window.Pin);
        TrustedPeer? pairedOnCamera = null;
        camera.Listener.Pairing.PeerPaired += p => pairedOnCamera = p;

        var peer = await ControlConnector.PairAsync(camera.EndPoint, viewer.Identity, viewer.Trust, window.Pin, PeerPermissions.SendStreams, TestUtil.Token);

        Assert.Equal(camera.Identity.DeviceId, peer.DeviceId);
        Assert.Equal("Camera PC", peer.DisplayName);
        Assert.Equal(camera.Identity.FingerprintHex, peer.FingerprintHex);
        Assert.Equal(camera.Identity.Certificate.RawData, peer.CertificateDer);
        Assert.True(viewer.Trust.TryGet(camera.Identity.DeviceId, out var onViewer));
        Assert.Equal(PeerPermissions.SendStreams, onViewer.Permissions);
        Assert.True(camera.Trust.TryGet(viewer.Identity.DeviceId, out var onCamera));
        Assert.Equal(PeerPermissions.ViewStreams | PeerPermissions.Ptz, onCamera.Permissions);
        Assert.Equal(viewer.Identity.FingerprintHex, onCamera.FingerprintHex);
        Assert.Equal(viewer.Identity.Certificate.RawData, onCamera.CertificateDer);
        Assert.Equal("Viewer PC", onCamera.DisplayName);
        Assert.NotNull(pairedOnCamera);
        Assert.False(window.IsOpen);
        Assert.Equal("paired", window.ClosedReason);
        Assert.Null(camera.Listener.Pairing.CurrentWindow);

        // The stored certificate verifies signatures made by the peer.
        var signature = viewer.Identity.Sign("envelope"u8);
        Assert.True(DeviceIdentity.Verify(onCamera.CertificateDer, "envelope"u8, signature));
        Assert.False(DeviceIdentity.Verify(onCamera.CertificateDer, "tampered"u8, signature));

        var accepted = new TaskCompletionSource<ControlConnection>();
        camera.Listener.Accepted += c =>
        {
            c.MessageReceived += (conn, m) =>
            {
                if (m.Type == "echo")
                {
                    _ = conn.SendAsync(ControlMessage.Reply(m, "echo.reply", m.Body), CancellationToken.None);
                }
            };
            accepted.TrySetResult(c);
            return Task.CompletedTask;
        };
        await using var connection = await ControlConnector.ConnectAsync(camera.EndPoint, viewer.Identity, viewer.Trust, camera.Identity.DeviceId, TestUtil.Token);
        var serverSide = await TestUtil.WithTimeout(accepted.Task);
        Assert.Equal(viewer.Identity.DeviceId, serverSide.RemoteDeviceId);
        Assert.Equal("Viewer PC", serverSide.RemoteDisplayName);
        Assert.Equal(camera.Identity.DeviceId, connection.RemoteDeviceId);
        Assert.Equal(connection.LocalEndPoint, serverSide.RemoteEndPoint);
        Assert.Equal(camera.EndPoint, serverSide.LocalEndPoint);

        var reply = await connection.RequestAsync(ControlMessage.Create("echo", new { value = 42 }), TimeSpan.FromSeconds(5), TestUtil.Token);
        Assert.Equal("echo.reply", reply.Type);
        Assert.Equal(42, reply.Body.GetProperty("value").GetInt32());
    }

    [Fact]
    public async Task Wrong_pin_fails_and_consumes_attempts_until_the_window_closes()
    {
        await using var camera = new Device("Camera");
        await using var attacker = new Device("Attacker");
        camera.Listen();
        var window = camera.Listener!.Pairing.Open(TimeSpan.FromSeconds(30));
        var wrong = TestUtil.WrongPin(window.Pin);

        for (var i = 1; i <= PairingWindow.MaxAttempts; i++)
        {
            var ex = await Assert.ThrowsAsync<PairingFailedException>(() =>
                ControlConnector.PairAsync(camera.EndPoint, attacker.Identity, attacker.Trust, wrong, PeerPermissions.All, TestUtil.Token));
            Assert.Equal("wrong-pin", ex.Reason);
            Assert.Equal(PairingWindow.MaxAttempts - i, ex.RemainingAttempts);
            Assert.Equal(PairingWindow.MaxAttempts - i, window.RemainingAttempts);
        }
        Assert.False(window.IsOpen);
        Assert.Equal("attempts-exhausted", window.ClosedReason);
        Assert.Null(camera.Listener.Pairing.CurrentWindow);

        // Even the right PIN no longer works.
        var closed = await Assert.ThrowsAsync<PairingFailedException>(() =>
            ControlConnector.PairAsync(camera.EndPoint, attacker.Identity, attacker.Trust, window.Pin, PeerPermissions.All, TestUtil.Token));
        Assert.Equal("pairing-closed", closed.Reason);
        Assert.Empty(camera.Trust.Peers);
        Assert.Empty(attacker.Trust.Peers);
    }

    [Fact]
    public async Task Expired_window_rejects_the_correct_pin()
    {
        await using var camera = new Device("Camera");
        await using var viewer = new Device("Viewer");
        camera.Listen();
        var window = camera.Listener!.Pairing.Open(TimeSpan.FromMilliseconds(300));
        await Task.Delay(450);
        var ex = await Assert.ThrowsAsync<PairingFailedException>(() =>
            ControlConnector.PairAsync(camera.EndPoint, viewer.Identity, viewer.Trust, window.Pin, PeerPermissions.All, TestUtil.Token));
        Assert.Equal("pairing-closed", ex.Reason);
        Assert.Equal("expired", window.ClosedReason);
        Assert.Empty(camera.Trust.Peers);
    }

    [Fact]
    public async Task Pin_is_single_use_and_no_window_means_no_pairing()
    {
        await using var camera = new Device("Camera");
        await using var first = new Device("First");
        await using var second = new Device("Second");
        camera.Listen();
        await Assert.ThrowsAsync<PairingFailedException>(() =>
            ControlConnector.PairAsync(camera.EndPoint, first.Identity, first.Trust, "123456", PeerPermissions.All, TestUtil.Token));

        var window = camera.Listener!.Pairing.Open(TimeSpan.FromSeconds(30));
        await ControlConnector.PairAsync(camera.EndPoint, first.Identity, first.Trust, window.Pin, PeerPermissions.All, TestUtil.Token);
        var ex = await Assert.ThrowsAsync<PairingFailedException>(() =>
            ControlConnector.PairAsync(camera.EndPoint, second.Identity, second.Trust, window.Pin, PeerPermissions.All, TestUtil.Token));
        Assert.Equal("pairing-closed", ex.Reason);
        Assert.False(camera.Trust.Contains(second.Identity.DeviceId));
    }

    [Fact]
    public async Task Opening_a_new_window_replaces_the_previous_one()
    {
        await using var camera = new Device("Camera");
        await using var viewer = new Device("Viewer");
        camera.Listen();
        var oldWindow = camera.Listener!.Pairing.Open(TimeSpan.FromSeconds(30));
        var newWindow = camera.Listener.Pairing.Open(TimeSpan.FromSeconds(30));
        Assert.Equal("replaced", oldWindow.ClosedReason);
        Assert.Same(newWindow, camera.Listener.Pairing.CurrentWindow);
        if (oldWindow.Pin != newWindow.Pin)
        {
            await Assert.ThrowsAsync<PairingFailedException>(() =>
                ControlConnector.PairAsync(camera.EndPoint, viewer.Identity, viewer.Trust, oldWindow.Pin, PeerPermissions.All, TestUtil.Token));
        }
        await ControlConnector.PairAsync(camera.EndPoint, viewer.Identity, viewer.Trust, newWindow.Pin, PeerPermissions.All, TestUtil.Token);
    }

    [Fact]
    public async Task Relaying_mitm_with_correct_pin_fails_channel_binding()
    {
        await using var camera = new Device("Camera");
        await using var viewer = new Device("Viewer");
        using var mitm = DeviceIdentity.Create("Camera");
        camera.Listen();
        var window = camera.Listener!.Pairing.Open(TimeSpan.FromSeconds(30));
        await using var proxy = new TlsTerminatingProxy(mitm, camera.EndPoint);

        var ex = await Assert.ThrowsAsync<PairingFailedException>(() =>
            ControlConnector.PairAsync(proxy.EndPoint, viewer.Identity, viewer.Trust, window.Pin, PeerPermissions.All, TestUtil.Token));
        Assert.Equal("channel-binding", ex.Reason);
        Assert.True(proxy.RelayedBytes > 0, "the proxy really relayed the SRP exchange");
        Assert.Empty(camera.Trust.Peers);
        Assert.Empty(viewer.Trust.Peers);
        Assert.Equal(PairingWindow.MaxAttempts - 1, window.RemainingAttempts);
    }

    [Fact]
    public async Task Pairing_connection_rejects_non_pairing_messages_and_disconnects()
    {
        await using var camera = new Device("Camera");
        using var raw = DeviceIdentity.Create("Raw");
        camera.Listen();
        var window = camera.Listener!.Pairing.Open(TimeSpan.FromSeconds(30));
        var (client, ssl) = await Tls.ConnectAsync(camera.EndPoint, Tls.CreateContext(raw), TestUtil.Token);
        using (client)
        await using (ssl)
        {
            await ControlFraming.WriteAsync(ssl, ControlMessage.Internal(WireTypes.Hello, new PairingProtocol.HelloBody(1, "pair", "Raw")), TestUtil.Token);
            var challenge = await ControlFraming.ReadAsync(ssl, new byte[4], TestUtil.Token);
            Assert.Equal(WireTypes.PairChallenge, challenge!.Type);
            await ControlFraming.WriteAsync(ssl, ControlMessage.Create("subscribe", new { stream = 1 }), TestUtil.Token);
            var sw = Stopwatch.StartNew();
            var next = await ReadOrNullAsync(ssl);
            Assert.Null(next);
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2));
        }
        Assert.Empty(camera.Trust.Peers);
        Assert.True(window.IsOpen);
        Assert.Equal(PairingWindow.MaxAttempts, window.RemainingAttempts);
    }

    internal static async Task<ControlMessage?> ReadOrNullAsync(Stream stream)
    {
        try
        {
            return await ControlFraming.ReadAsync(stream, new byte[4], TestUtil.Token);
        }
        catch (Exception ex) when (ex is IOException or EndOfStreamException or ObjectDisposedException)
        {
            return null;
        }
    }
}

/// <summary>An active MITM: terminates the client's TLS with its own certificate and opens its own TLS to the target.</summary>
internal sealed class TlsTerminatingProxy : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly DeviceIdentity _identity;
    private readonly IPEndPoint _target;
    private readonly CancellationTokenSource _cts = new();
    private long _relayed;

    public TlsTerminatingProxy(DeviceIdentity identity, IPEndPoint target)
    {
        _identity = identity;
        _target = target;
        _listener.Start();
        _ = AcceptAsync();
    }

    public IPEndPoint EndPoint => (IPEndPoint)_listener.LocalEndpoint;

    public long RelayedBytes => Interlocked.Read(ref _relayed);

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync();
        _listener.Stop();
        _cts.Dispose();
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                var inbound = await _listener.AcceptTcpClientAsync(_cts.Token);
                _ = HandleAsync(inbound);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
        {
        }
    }

    private async Task HandleAsync(TcpClient inbound)
    {
        var context = Tls.CreateContext(_identity);
        using (inbound)
        await using (var clientSide = new SslStream(inbound.GetStream()))
        {
            try
            {
                await clientSide.AuthenticateAsServerAsync(Tls.ServerOptions(context), _cts.Token);
                var (outbound, serverSide) = await Tls.ConnectAsync(_target, context, _cts.Token);
                using (outbound)
                await using (serverSide)
                {
                    await Task.WhenAny(PumpAsync(clientSide, serverSide), PumpAsync(serverSide, clientSide));
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or System.Security.Authentication.AuthenticationException or ObjectDisposedException)
            {
            }
        }
    }

    private async Task PumpAsync(Stream from, Stream to)
    {
        var buffer = new byte[16384];
        try
        {
            int n;
            while ((n = await from.ReadAsync(buffer, _cts.Token)) > 0)
            {
                Interlocked.Add(ref _relayed, n);
                await to.WriteAsync(buffer.AsMemory(0, n), _cts.Token);
                await to.FlushAsync(_cts.Token);
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
        }
    }
}
