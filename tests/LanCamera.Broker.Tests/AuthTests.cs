using System.Net;
using System.Net.Sockets;
using LanCamera.Broker.Client;

namespace LanCamera.Broker.Tests;

public sealed class AuthTests
{
    [Fact]
    public async Task UnregisteredDevice_IsRejected_AndDoesNotRetry()
    {
        using var a = new TestDevice();
        using var stranger = new TestDevice();
        await using var host = await BrokerTestHost.StartAsync(BrokerTestHost.Allow(a));
        await using var c = host.CreateClient(stranger);
        var states = new List<BrokerState>();
        c.StateChanged += (s, _) =>
        {
            lock (states) states.Add(s);
        };
        await c.StartAsync();
        Assert.Equal(BrokerState.Rejected, await Wait.ForStateAsync(c, s => s == BrokerState.Rejected));
        Assert.Equal(BrokerReasons.NotAllowed, c.LastReason);
        await Task.Delay(600);
        lock (states) Assert.DoesNotContain(BrokerState.Online, states);
        Assert.Equal(BrokerState.Rejected, c.State); // no reconnect loop
        await Assert.ThrowsAsync<InvalidOperationException>(() => c.WaitUntilOnlineAsync(CancellationToken.None));
        var r = await c.SendAsync(a.Id, Guid.NewGuid().ToString(), new byte[] { 1 }, TimeSpan.FromSeconds(5), CancellationToken.None);
        Assert.Equal(SendStatus.Offline, r.Status);
    }

    [Fact]
    public async Task BadSignature_IsRejected()
    {
        using var a = new TestDevice();
        using var other = new TestDevice();
        await using var host = await BrokerTestHost.StartAsync(BrokerTestHost.Allow(a));
        // signs with a different key than the presented public key
        await using var c = host.CreateClient(a, sign: data => other.Sign(data));
        await c.StartAsync();
        Assert.Equal(BrokerState.Rejected, await Wait.ForStateAsync(c, s => s == BrokerState.Rejected));
        Assert.Equal(BrokerReasons.BadSignature, c.LastReason);
    }

    [Fact]
    public async Task SignatureOverWrongNonce_IsRejected()
    {
        using var a = new TestDevice();
        await using var host = await BrokerTestHost.StartAsync(BrokerTestHost.Allow(a));
        await using var raw = await RawConnection.OpenAsync(host);
        var wrongNonce = new byte[32];
        await raw.SendAsync(new BrokerWireMessage
        {
            Type = "hello",
            DeviceId = a.Id,
            PublicKey = a.Spki,
            Signature = a.Sign(BrokerProtocol.BuildHelloSigningInput(wrongNonce, a.Id)),
        });
        Assert.Equal(BrokerCloseCodes.BadSignature, await raw.WaitCloseAsync());
    }

    [Fact]
    public async Task DeviceIdNotMatchingPublicKey_IsRejected()
    {
        using var a = new TestDevice();
        using var mallory = new TestDevice();
        await using var host = await BrokerTestHost.StartAsync(BrokerTestHost.Allow(a));
        await using var raw = await RawConnection.OpenAsync(host);
        // claims A's id, presents and signs with its own key (valid signature, wrong binding)
        await raw.SendAsync(new BrokerWireMessage
        {
            Type = "hello",
            DeviceId = a.Id,
            PublicKey = mallory.Spki,
            Signature = mallory.Sign(BrokerProtocol.BuildHelloSigningInput(raw.Nonce, a.Id)),
        });
        Assert.Equal(BrokerCloseCodes.DeviceIdMismatch, await raw.WaitCloseAsync());
        Assert.Equal(0, host.Handle.GetStats().OnlineDevices);

        // and the client refuses to be constructed with a mismatched identity
        Assert.Throws<ArgumentException>(() => new BrokerClient(new BrokerClientOptions
        {
            ServerUri = host.Uri,
            DeviceId = a.Id,
            PublicKeySpki = mallory.Spki,
            Sign = mallory.Sign,
        }));
    }

    [Fact]
    public async Task AuthTimeout_ClosesSilentConnection()
    {
        var cfg = new BrokerConfig();
        cfg.Limits.AuthTimeoutSeconds = 1;
        await using var host = await BrokerTestHost.StartAsync(cfg);
        await using var raw = await RawConnection.OpenAsync(host);
        Assert.Equal(BrokerCloseCodes.AuthTimeout, await raw.WaitCloseAsync(4000));
    }

    [Theory]
    [InlineData("http://127.0.0.1:1234/")]
    [InlineData("ws://127.0.0.1:1234/v1/connect")]
    [InlineData("ftp://127.0.0.1/")]
    [InlineData("https://user:pw@127.0.0.1/")]
    public void PlainOrInvalidUrl_IsRefusedByClient(string url)
    {
        using var a = new TestDevice();
        Assert.Throws<ArgumentException>(() => new BrokerClient(new BrokerClientOptions
        {
            ServerUri = new Uri(url),
            DeviceId = a.Id,
            PublicKeySpki = a.Spki,
            Sign = a.Sign,
        }));
    }

    [Fact]
    public void ConnectUri_IsNormalized()
    {
        Assert.Equal("wss://127.0.0.1:5001/v1/connect", BrokerClient.BuildConnectUri(new Uri("https://127.0.0.1:5001")).ToString());
        Assert.Equal("wss://example.test/base/v1/connect", BrokerClient.BuildConnectUri(new Uri("https://example.test/base/?x=1")).ToString());
        Assert.Equal("wss://[::1]:9/v1/connect", BrokerClient.BuildConnectUri(new Uri("wss://[::1]:9/v1/connect")).ToString());
    }

    [Fact]
    public async Task PinnedCertificateMismatch_IsRejected()
    {
        using var a = new TestDevice();
        await using var host = await BrokerTestHost.StartAsync(BrokerTestHost.Allow(a));
        using var otherCert = DevCertificate.Create(TimeSpan.FromDays(1));
        await using var c = host.CreateClient(a, validator: BrokerClientOptions.PinCertificate(otherCert));
        var seen = new System.Collections.Concurrent.ConcurrentQueue<(BrokerState, string?)>();
        c.StateChanged += (st, r) => seen.Enqueue((st, r));
        await c.StartAsync();
        await Task.Delay(1000);
        Assert.DoesNotContain(seen, x => x.Item1 == BrokerState.Online);
        var offline = seen.Where(x => x.Item1 == BrokerState.Offline).ToList();
        Assert.NotEmpty(offline);
        Assert.All(offline, x => Assert.Equal("tls_failed", x.Item2));
        Assert.Equal(0, host.Handle.GetStats().OnlineDevices);
        Assert.DoesNotContain("auth ok", host.Log.All, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OsValidation_RejectsUntrustedSelfSignedCertificate()
    {
        using var a = new TestDevice();
        await using var host = await BrokerTestHost.StartAsync(BrokerTestHost.Allow(a));
        await using var c = host.CreateClient(a, osValidation: true);
        var seen = new System.Collections.Concurrent.ConcurrentQueue<(BrokerState, string?)>();
        c.StateChanged += (st, r) => seen.Enqueue((st, r));
        await c.StartAsync();
        await Task.Delay(1000);
        Assert.DoesNotContain(seen, x => x.Item1 == BrokerState.Online);
        var offline = seen.Where(x => x.Item1 == BrokerState.Offline).ToList();
        Assert.NotEmpty(offline);
        Assert.All(offline, x => Assert.Equal("tls_failed", x.Item2));
    }

    [Fact]
    public async Task EnrollmentToken_IsOneTime_AndExpires()
    {
        using var a = new TestDevice();
        using var b = new TestDevice();
        using var late = new TestDevice();
        var cfg = new BrokerConfig
        {
            EnrollmentTokens =
            [
                new EnrollmentTokenEntry { Sha256 = BrokerConfig.HashToken("enroll-ok-1"), ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5) },
                new EnrollmentTokenEntry { Sha256 = BrokerConfig.HashToken("enroll-old"), ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1) },
            ],
        };
        var statePath = Path.Combine(Path.GetTempPath(), "lcb-state-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            await using (var host = await BrokerTestHost.StartAsync(cfg, statePath: statePath))
            {
                await using (var ca = host.CreateClient(a, enrollmentToken: "enroll-ok-1"))
                {
                    await ca.StartAsync();
                    await ca.WaitUntilOnlineAsync(new CancellationTokenSource(5000).Token);
                }
                // reused token
                await using (var cb = host.CreateClient(b, enrollmentToken: "enroll-ok-1"))
                {
                    await cb.StartAsync();
                    await Wait.ForStateAsync(cb, s => s == BrokerState.Rejected);
                    Assert.Equal(BrokerReasons.EnrollmentInvalid, cb.LastReason);
                }
                // expired token
                await using (var cl = host.CreateClient(late, enrollmentToken: "enroll-old"))
                {
                    await cl.StartAsync();
                    await Wait.ForStateAsync(cl, s => s == BrokerState.Rejected);
                    Assert.Equal(BrokerReasons.EnrollmentInvalid, cl.LastReason);
                }
                // enrolled device reconnects without a token
                await using var again = await host.ConnectAsync(a);
            }
            // enrollment and token consumption survive a restart
            var state = await File.ReadAllTextAsync(statePath);
            Assert.Contains(a.Id, state, StringComparison.Ordinal);
            Assert.DoesNotContain("enroll-ok-1", state, StringComparison.Ordinal);
            await using (var host2 = await BrokerTestHost.StartAsync(cfg, statePath: statePath))
            {
                await using var again = await host2.ConnectAsync(a);
                await using var cb = host2.CreateClient(b, enrollmentToken: "enroll-ok-1");
                await cb.StartAsync();
                await Wait.ForStateAsync(cb, s => s == BrokerState.Rejected);
            }
        }
        finally
        {
            File.Delete(statePath);
        }
    }

    [Fact]
    public async Task ClientWithoutStart_MakesNoConnection()
    {
        // stand-in broker endpoint: count TCP accepts
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var a = new TestDevice();
        var c = new BrokerClient(new BrokerClientOptions
        {
            ServerUri = new Uri($"https://127.0.0.1:{port}/"),
            DeviceId = a.Id,
            PublicKeySpki = a.Spki,
            Sign = a.Sign,
            ReconnectMin = TimeSpan.FromMilliseconds(100),
            ReconnectMax = TimeSpan.FromMilliseconds(200),
        });
        try
        {
            using var cts = new CancellationTokenSource(700);
            var accept = listener.AcceptTcpClientAsync(cts.Token).AsTask();
            await Task.WhenAny(accept, Task.Delay(800));
            Assert.False(accept.IsCompletedSuccessfully, "client connected without StartAsync");
            Assert.Equal(BrokerState.Disabled, c.State);
            var r = await c.SendAsync(a.Id[..31] + "0", "r1", new byte[] { 1 }, TimeSpan.FromSeconds(1), CancellationToken.None);
            Assert.Equal(SendStatus.Offline, r.Status);

            await c.StartAsync();
            using var cts2 = new CancellationTokenSource(3000);
            using var tcp = await listener.AcceptTcpClientAsync(cts2.Token); // now it does connect
        }
        finally
        {
            await c.DisposeAsync();
        }
        Assert.Equal(BrokerState.Disabled, c.State);
    }

    [Theory]
    [InlineData("http://127.0.0.1:0", false)]
    [InlineData("https://0.0.0.0:0", false)]
    [InlineData("https://*:0", false)]
    [InlineData("https://192.168.1.10:443", false)]
    [InlineData("https://broker.example.test:443", true)]
    [InlineData("https://127.0.0.1:0/path", false)]
    public void ListenUrl_RemoteOrPlainIsRefused(string url, bool allowRemote)
    {
        Assert.Throws<ArgumentException>(() => BrokerHost.ParseListenUrl(url, allowRemote));
    }

    [Fact]
    public void ListenUrl_LoopbackAndExplicitRemote()
    {
        Assert.True(IPAddress.IsLoopback(BrokerHost.ParseListenUrl("https://127.0.0.1:0", false).Address));
        Assert.True(IPAddress.IsLoopback(BrokerHost.ParseListenUrl("https://[::1]:5000", false).Address));
        Assert.True(IPAddress.IsLoopback(BrokerHost.ParseListenUrl("https://localhost:5000", false).Address));
        Assert.Equal(IPAddress.Any, BrokerHost.ParseListenUrl("https://0.0.0.0:5000", true).Address);
    }

    [Fact]
    public async Task BrowserOrigin_IsRefused()
    {
        await using var host = await BrokerTestHost.StartAsync();
        using var ws = new System.Net.WebSockets.ClientWebSocket();
        var pin = BrokerClientOptions.PinCertificate(host.Certificate);
        ws.Options.RemoteCertificateValidationCallback = (_, cert, _, _) => cert is System.Security.Cryptography.X509Certificates.X509Certificate2 x && pin(x);
        ws.Options.SetRequestHeader("Origin", "https://evil.example.test");
        await Assert.ThrowsAnyAsync<System.Net.WebSockets.WebSocketException>(() =>
            ws.ConnectAsync(BrokerClient.BuildConnectUri(host.Uri), CancellationToken.None));
    }
}
