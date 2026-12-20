using System.Net;
using System.Security.Cryptography.X509Certificates;
using LanCamera.Broker;
using LanCamera.Broker.Client;
using LanCamera.Runtime.Net;
using LanCamera.Transport;

namespace LanCamera.Runtime.Tests;

public sealed class BrokerPathTests
{
    private static TrustedPeer Peer(LanCameraNode n) => new(n.Identity.DeviceId, n.Profile.Name,
        n.Identity.FingerprintHex, PeerPermissions.ViewStreams, DateTimeOffset.UtcNow, n.Identity.Certificate.RawData);

    [Fact]
    public async Task Broker_only_exchanges_addresses_between_trusted_loopback_nodes()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var profile = new NodeProfile { Role = NodeRole.Sender, TestProfile = true,
                OutputChannel = null, ControlPort = 0, MediaPort = 0 };
            await using var a = new LanCameraNode(Path.Combine(root.FullName, "a"), profile);
            await using var b = new LanCameraNode(Path.Combine(root.FullName, "b"), profile);
            await using var off = new LanCameraNode(Path.Combine(root.FullName, "off"), profile);
            var cert = Path.Combine(root.FullName, "test.cer");
            await using var server = await BrokerHost.StartAsync(new BrokerHostOptions
            {
                Urls = ["https://127.0.0.1:0"],
                Config = new BrokerConfig { AllowedDevices = [a.Identity.DeviceId, b.Identity.DeviceId] },
            });
            await File.WriteAllBytesAsync(cert, server.Certificate.Export(X509ContentType.Cert));
            var broker = new BrokerSettings { Enabled = true, Url = server.BaseUri.ToString(), PinnedCertificatePath = cert };
            a.UpdateProfile(p => p with { Broker = broker });
            b.UpdateProfile(p => p with { Broker = broker });
            await off.StartAsync();
            await a.StartAsync();
            await b.StartAsync();
            await Eventually(() => a.BrokerState == BrokerState.Online && b.BrokerState == BrokerState.Online);
            Assert.Null(a.Session(b.Identity.DeviceId));
            Assert.Empty(a.Profile.ManualPeers);
            Assert.False(a.Profile.DiscoveryEnabled);
            a.Trust.AddOrUpdate(Peer(b));
            b.Trust.AddOrUpdate(Peer(a));
            await Eventually(() => a.Session(b.Identity.DeviceId) != null && b.Session(a.Identity.DeviceId) != null);
            Assert.True(a.BrokerHintsAccepted + b.BrokerHintsAccepted > 0);
            Assert.True(IPAddress.IsLoopback(a.Session(b.Identity.DeviceId)!.Connection.RemoteEndPoint.Address));
            Assert.Equal(BrokerState.Disabled, off.BrokerState);
            Assert.Equal(0, off.BrokerHintsSent);
            Assert.Null(off.Session(a.Identity.DeviceId));
        }
        finally { root.Delete(true); }
    }

    private static async Task Eventually(Func<bool> ready)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (!ready()) await Task.Delay(100, timeout.Token);
    }
}
