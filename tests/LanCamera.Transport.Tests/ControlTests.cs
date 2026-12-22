using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Text;
using Xunit.Abstractions;

namespace LanCamera.Transport.Tests;

public class ControlTests(ITestOutputHelper output)
{
    private static async Task<(Device Camera, Device Viewer)> PairedAsync()
    {
        var camera = new Device("Camera");
        var viewer = new Device("Viewer");
        camera.Listen();
        await TestUtil.PairAsync(camera, viewer);
        return (camera, viewer);
    }

    private static TaskCompletionSource<ControlConnection> CaptureAccepted(Device device)
    {
        var tcs = new TaskCompletionSource<ControlConnection>(TaskCreationOptions.RunContinuationsAsynchronously);
        device.Listener!.Accepted += c =>
        {
            tcs.TrySetResult(c);
            return Task.CompletedTask;
        };
        return tcs;
    }

    private static Task<string> ClosedReason(ControlConnection connection)
    {
        var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.Closed += (_, reason) => tcs.TrySetResult(reason);
        return tcs.Task;
    }

    [Fact]
    public async Task Unpaired_device_is_rejected_by_the_listener()
    {
        await using var camera = new Device("Camera");
        await using var stranger = new Device("Stranger");
        camera.Listen();
        var accepted = CaptureAccepted(camera);
        // The stranger knows the camera's certificate (e.g. from discovery) but the camera never paired with it.
        stranger.Trust.AddOrUpdate(new TrustedPeer(camera.Identity.DeviceId, "Camera", camera.Identity.FingerprintHex, PeerPermissions.All, DateTimeOffset.UtcNow));
        var ex = await Assert.ThrowsAsync<TransportAuthenticationException>(() =>
            ControlConnector.ConnectAsync(camera.EndPoint, stranger.Identity, stranger.Trust, camera.Identity.DeviceId, TestUtil.Token));
        Assert.Contains("not-trusted", ex.Message);
        await Task.Delay(100);
        Assert.False(accepted.Task.IsCompleted);
        Assert.Empty(camera.Listener!.Connections);
    }

    [Fact]
    public async Task Connector_refuses_unknown_devices_wrong_expected_id_and_fingerprint_mismatch()
    {
        var (camera, viewer) = await PairedAsync();
        await using var _c = camera;
        await using var _v = viewer;
        await using var impostor = new Device("Camera"); // same display name, different key
        impostor.Listen();
        impostor.Trust.AddOrUpdate(new TrustedPeer(viewer.Identity.DeviceId, "Viewer", viewer.Identity.FingerprintHex, PeerPermissions.All, DateTimeOffset.UtcNow));

        // Not paired at all.
        await Assert.ThrowsAsync<TransportAuthenticationException>(() =>
            ControlConnector.ConnectAsync(camera.EndPoint, viewer.Identity, viewer.Trust, impostor.Identity.DeviceId, TestUtil.Token));
        // Impostor answers at the address where the camera is expected.
        var ex = await Assert.ThrowsAsync<TransportAuthenticationException>(() =>
            ControlConnector.ConnectAsync(impostor.EndPoint, viewer.Identity, viewer.Trust, camera.Identity.DeviceId, TestUtil.Token));
        Assert.Contains("different device", ex.Message);
        // Same device ID but a certificate other than the pinned one.
        viewer.Trust.TryGet(camera.Identity.DeviceId, out var pinned);
        viewer.Trust.AddOrUpdate(pinned! with { FingerprintHex = impostor.Identity.FingerprintHex, CertificateDer = null });
        ex = await Assert.ThrowsAsync<TransportAuthenticationException>(() =>
            ControlConnector.ConnectAsync(camera.EndPoint, viewer.Identity, viewer.Trust, camera.Identity.DeviceId, TestUtil.Token));
        Assert.Contains("does not match", ex.Message);
        Assert.Empty(camera.Listener!.Connections);
        Assert.Empty(impostor.Listener!.Connections);
    }

    [Fact]
    public async Task Removed_peer_cannot_reconnect()
    {
        var (camera, viewer) = await PairedAsync();
        await using var _c = camera;
        await using var _v = viewer;
        await using (await ControlConnector.ConnectAsync(camera.EndPoint, viewer.Identity, viewer.Trust, camera.Identity.DeviceId, TestUtil.Token))
        {
        }
        Assert.True(camera.Trust.Remove(viewer.Identity.DeviceId));
        var ex = await Assert.ThrowsAsync<TransportAuthenticationException>(() =>
            ControlConnector.ConnectAsync(camera.EndPoint, viewer.Identity, viewer.Trust, camera.Identity.DeviceId, TestUtil.Token));
        Assert.Contains("not-trusted", ex.Message);
    }

    [Fact]
    public async Task Removing_a_peer_closes_its_live_connection_immediately_on_both_sides()
    {
        var (camera, viewer) = await PairedAsync();
        await using var _c = camera;
        await using var _v = viewer;
        var accepted = CaptureAccepted(camera);
        await using var client = await ControlConnector.ConnectAsync(camera.EndPoint, viewer.Identity, viewer.Trust, camera.Identity.DeviceId, TestUtil.Token);
        var server = await TestUtil.WithTimeout(accepted.Task);
        var serverClosed = ClosedReason(server);
        var clientClosed = ClosedReason(client);
        var received = 0;
        server.MessageReceived += (_, _) => Interlocked.Increment(ref received);
        await client.SendAsync(ControlMessage.Create("before"), TestUtil.Token);
        await WaitUntil(() => Volatile.Read(ref received) == 1);

        var sw = Stopwatch.StartNew();
        camera.Trust.Remove(viewer.Identity.DeviceId);
        Assert.True(server.IsClosed, "closed synchronously inside Remove");
        Assert.Equal("revoked", await TestUtil.WithTimeout(serverClosed));
        var clientReason = await TestUtil.WithTimeout(clientClosed, TimeSpan.FromSeconds(2));
        var elapsed = sw.Elapsed;
        output.WriteLine($"METRIC revoke_to_client_close_ms={elapsed.TotalMilliseconds:F1} client_reason={clientReason}");
        Assert.Equal("remote-closed: revoked", clientReason);
        Assert.True(elapsed < TimeSpan.FromMilliseconds(500));
        await Assert.ThrowsAsync<IOException>(() => server.SendAsync(ControlMessage.Create("after"), TestUtil.Token));
        Assert.Equal(1, Volatile.Read(ref received));
        await WaitUntil(() => camera.Listener!.Connections.Count == 0);
    }

    [Fact]
    public async Task Request_response_matching_and_concurrent_requests()
    {
        var (camera, viewer) = await PairedAsync();
        await using var _c = camera;
        await using var _v = viewer;
        camera.Listener!.Accepted += c =>
        {
            c.MessageReceived += (conn, m) =>
            {
                var n = m.Body.GetProperty("n").GetInt32();
                // Reply out of order to prove Id/ReplyTo matching.
                _ = Task.Run(async () =>
                {
                    await Task.Delay((10 - (n % 10)) * 3);
                    await conn.SendAsync(ControlMessage.Reply(m, "square", new { n, sq = n * n }), CancellationToken.None);
                });
            };
            return Task.CompletedTask;
        };
        await using var client = await ControlConnector.ConnectAsync(camera.EndPoint, viewer.Identity, viewer.Trust, camera.Identity.DeviceId, TestUtil.Token);
        var tasks = Enumerable.Range(0, 50).Select(n => client.RequestAsync(ControlMessage.Create("calc", new { n }), TimeSpan.FromSeconds(5), TestUtil.Token)).ToArray();
        var replies = await Task.WhenAll(tasks);
        for (var n = 0; n < 50; n++)
        {
            Assert.Equal(n * n, replies[n].Body.GetProperty("sq").GetInt32());
        }
        await Assert.ThrowsAsync<TimeoutException>(() => client.RequestAsync(ControlMessage.Create("calc", new { n = 1 }) with { Type = "calc", Body = System.Text.Json.JsonDocument.Parse("{\"n\":1}").RootElement } with { Id = "x" }, TimeSpan.FromMilliseconds(1), TestUtil.Token));
        await Assert.ThrowsAsync<ArgumentException>(() => client.SendAsync(ControlMessage.Create("lc.ping"), TestUtil.Token));
    }

    [Fact]
    public async Task Oversized_outgoing_message_is_refused_locally()
    {
        var (camera, viewer) = await PairedAsync();
        await using var _c = camera;
        await using var _v = viewer;
        await using var client = await ControlConnector.ConnectAsync(camera.EndPoint, viewer.Identity, viewer.Trust, camera.Identity.DeviceId, TestUtil.Token);
        var big = new string('x', ControlFraming.MaxMessageBytes);
        await Assert.ThrowsAsync<ArgumentException>(() => client.SendAsync(ControlMessage.Create("big", new { big }), TestUtil.Token));
        Assert.False(client.IsClosed);
        var nearLimit = new string('x', ControlFraming.MaxMessageBytes - 200);
        await client.SendAsync(ControlMessage.Create("ok", new { nearLimit }), TestUtil.Token);
    }

    [Theory]
    [InlineData("oversize")]
    [InlineData("invalid-json")]
    [InlineData("no-type")]
    [InlineData("zero-length")]
    public async Task Malformed_incoming_frames_close_the_connection(string kind)
    {
        var (camera, viewer) = await PairedAsync();
        await using var _c = camera;
        await using var _v = viewer;
        var accepted = CaptureAccepted(camera);
        var (client, ssl) = await Tls.ConnectAsync(camera.EndPoint, Tls.CreateContext(viewer.Identity), TestUtil.Token);
        using (client)
        await using (ssl)
        {
            await ControlFraming.WriteAsync(ssl, ControlMessage.Internal(WireTypes.Hello, new PairingProtocol.HelloBody(1, "session", "Viewer")), TestUtil.Token);
            Assert.Equal(WireTypes.Welcome, (await ControlFraming.ReadAsync(ssl, new byte[4], TestUtil.Token))!.Type);
            var server = await TestUtil.WithTimeout(accepted.Task);
            var closed = ClosedReason(server);
            var received = 0;
            server.MessageReceived += (_, _) => received++;

            byte[] frame = kind switch
            {
                "oversize" => Frame(new byte[ControlFraming.MaxMessageBytes + 1]),
                "invalid-json" => Frame(Encoding.UTF8.GetBytes("{\"type\":\"x\", nope")),
                "no-type" => Frame(Encoding.UTF8.GetBytes("{\"body\":{}}")),
                _ => new byte[4],
            };
            if (kind == "oversize")
            {
                await ssl.WriteAsync(frame.AsMemory(0, 4), TestUtil.Token); // the header alone must trigger the close
            }
            else
            {
                await ssl.WriteAsync(frame, TestUtil.Token);
            }
            await ssl.FlushAsync(TestUtil.Token);
            var reason = await TestUtil.WithTimeout(closed, TimeSpan.FromSeconds(3));
            Assert.StartsWith("protocol-error", reason);
            Assert.Equal(0, received);
        }
    }

    [Fact]
    public async Task Heartbeat_detects_a_silent_peer_within_3_5_seconds()
    {
        var (camera, viewer) = await PairedAsync();
        await using var _c = camera;
        await using var _v = viewer;
        await using var proxy = new FreezableTcpProxy(camera.EndPoint);
        var accepted = CaptureAccepted(camera);
        await using var client = await ControlConnector.ConnectAsync(proxy.EndPoint, viewer.Identity, viewer.Trust, camera.Identity.DeviceId, TestUtil.Token);
        var server = await TestUtil.WithTimeout(accepted.Task);
        await WaitUntil(() => client.LastRtt is not null && server.LastRtt is not null, TimeSpan.FromSeconds(3));
        // Both ends run on the same clock here.
        Assert.InRange(client.RemoteClockOffset100ns!.Value, -200_000, 200_000);
        Assert.InRange(server.RemoteClockOffset100ns!.Value, -200_000, 200_000);
        output.WriteLine($"METRIC control_rtt_ms client={client.LastRtt!.Value.TotalMilliseconds:F2} server={server.LastRtt!.Value.TotalMilliseconds:F2}");

        var serverClosed = ClosedReason(server);
        var clientClosed = ClosedReason(client);
        var sw = Stopwatch.StartNew();
        proxy.Freeze();
        Assert.Equal("heartbeat-timeout", await TestUtil.WithTimeout(serverClosed, TimeSpan.FromSeconds(5)));
        var serverDetect = sw.Elapsed;
        Assert.Equal("heartbeat-timeout", await TestUtil.WithTimeout(clientClosed, TimeSpan.FromSeconds(5)));
        var clientDetect = sw.Elapsed;
        output.WriteLine($"METRIC heartbeat_detect_ms server={serverDetect.TotalMilliseconds:F0} client={clientDetect.TotalMilliseconds:F0}");
        Assert.True(serverDetect <= TimeSpan.FromSeconds(3.5), $"server {serverDetect}");
        Assert.True(clientDetect <= TimeSpan.FromSeconds(3.5), $"client {clientDetect}");
    }

    [Fact]
    public async Task Messages_sent_before_a_handler_is_attached_are_not_lost()
    {
        var (camera, viewer) = await PairedAsync();
        await using var _c = camera;
        await using var _v = viewer;
        camera.Listener!.Accepted += async c =>
        {
            for (var i = 0; i < 5; i++)
            {
                await c.SendAsync(ControlMessage.Create("hello", new { i }), CancellationToken.None);
            }
        };
        await using var client = await ControlConnector.ConnectAsync(camera.EndPoint, viewer.Identity, viewer.Trust, camera.Identity.DeviceId, TestUtil.Token);
        await Task.Delay(200);
        var got = new List<int>();
        client.MessageReceived += (_, m) =>
        {
            lock (got)
            {
                got.Add(m.Body.GetProperty("i").GetInt32());
            }
        };
        await WaitUntil(() =>
        {
            lock (got)
            {
                return got.Count == 5;
            }
        });
        Assert.Equal([0, 1, 2, 3, 4], got);
    }

    [Fact]
    public async Task Loopback_only_rejects_non_loopback_bind()
    {
        using var identity = DeviceIdentity.Create("x");
        Assert.Throws<ArgumentException>(() => new ControlListener(identity, new TrustStore(), new ControlListenerOptions { BindAddress = IPAddress.Any, LoopbackOnly = true }));
        Assert.Throws<ArgumentException>(() => new MediaSocket(new IPEndPoint(IPAddress.Any, 0), loopbackOnly: true));
        await using var listener = new ControlListener(identity, new TrustStore(), new ControlListenerOptions { BindAddress = IPAddress.IPv6Loopback, LoopbackOnly = true });
        listener.Start();
        Assert.Equal(IPAddress.IPv6Loopback, listener.LocalEndPoint.Address);
    }

    [Fact]
    public async Task Disposing_closes_the_peer_with_a_reason()
    {
        var (camera, viewer) = await PairedAsync();
        await using var _c = camera;
        await using var _v = viewer;
        var accepted = CaptureAccepted(camera);
        var client = await ControlConnector.ConnectAsync(camera.EndPoint, viewer.Identity, viewer.Trust, camera.Identity.DeviceId, TestUtil.Token);
        var server = await TestUtil.WithTimeout(accepted.Task);
        var closed = ClosedReason(server);
        await client.DisposeAsync();
        Assert.Equal("remote-closed: local-closed", await TestUtil.WithTimeout(closed, TimeSpan.FromSeconds(2)));
    }

    private static byte[] Frame(byte[] payload)
    {
        var frame = new byte[4 + payload.Length];
        BinaryPrimitives.WriteInt32BigEndian(frame, payload.Length);
        payload.CopyTo(frame, 4);
        return frame;
    }

    internal static async Task WaitUntil(Func<bool> condition, TimeSpan? timeout = null)
    {
        var deadline = Stopwatch.StartNew();
        while (!condition())
        {
            if (deadline.Elapsed > (timeout ?? TestUtil.Timeout))
            {
                throw new TimeoutException("Condition not met.");
            }
            await Task.Delay(10);
        }
    }
}
