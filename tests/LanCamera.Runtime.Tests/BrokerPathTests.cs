using System.Net;
using System.Security.Cryptography.X509Certificates;
using LanCamera.Broker;
using LanCamera.Broker.Client;
using LanCamera.Core;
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
            var profile = new NodeProfile { AutoUseReceived = false, ConfirmBeforeProgram = true, Role = NodeRole.Sender, TestProfile = true,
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

    [Fact]
    public async Task Direct_frames_and_independent_programs_survive_broker_restart()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var profile = new NodeProfile { AutoUseReceived = false, ConfirmBeforeProgram = true, Role = NodeRole.Receiver, TestProfile = true,
                OutputChannel = null, ControlPort = 0, MediaPort = 0, DefaultQuality = QualityProfile.P540.Name };
            await using var a = new LanCameraNode(Path.Combine(root.FullName, "a"), profile with
            {
                Role = NodeRole.Sender, TestSources = [new(1, 960, 540, 30, "same"), new(2, 960, 540, 30, "same")],
            });
            var runner = Environment.GetEnvironmentVariable("LCM_VCAM_TEST_RUNNER");
            var channel = "LanCamera.Test.Peer." + Guid.NewGuid().ToString("N");
            await using var b = new LanCameraNode(Path.Combine(root.FullName, "b"),
                profile with { OutputChannel = runner is null ? null : channel });
            await using var c = new LanCameraNode(Path.Combine(root.FullName, "c"), profile);
            using var cert = DevCertificate.Create(TimeSpan.FromDays(1));
            var config = new BrokerConfig { AllowedDevices = [a.Identity.DeviceId, b.Identity.DeviceId, c.Identity.DeviceId] };
            await using var server = await BrokerHost.StartAsync(new BrokerHostOptions { Certificate = cert, Config = config });
            var url = server.BaseUri.ToString();
            var pin = Path.Combine(root.FullName, "test.cer");
            await File.WriteAllBytesAsync(pin, cert.Export(X509ContentType.Cert));
            var broker = new BrokerSettings { Enabled = true, Url = url, PinnedCertificatePath = pin };
            foreach (var node in new[] { b, c })
            {
                node.Trust.AddOrUpdate(Peer(a));
                node.SetReceiving(a.Identity.DeviceId, true);
                a.Trust.AddOrUpdate(Peer(node));
            }
            foreach (var node in new[] { a, b, c })
            {
                node.UpdateProfile(p => p with { Broker = broker });
                await node.StartAsync();
            }
            var input = a.LocalInput("test-1");
            await Eventually(() => b.PeerAdvertises(input) && c.PeerAdvertises(input));
            Scene Shot(string name, float brightness, RectF crop) => new(name, name, LayoutKind.Single,
                [new SceneLayer(input, crop, RectF.Full, new ColorAdjust(Brightness: brightness))], Transition.Cut);
            var left = Shot("B", 0.2f, new RectF(0, 0, 0.5f, 1));
            var right = Shot("C", -0.2f, new RectF(0.5f, 0, 0.5f, 1));
            var bs = b.Switcher!;
            var cs = c.Switcher!;
            Assert.True(bs.Execute(new SetPreviewCommand("b", CommandSource.Desktop, left)).Ok);
            Assert.True(cs.Execute(new SetPreviewCommand("c", CommandSource.Desktop, right)).Ok);
            await Eventually(() => b.Composition!.IsReady(input) && c.Composition!.IsReady(input));
            Assert.True(bs.Execute(new TakeCommand("take", CommandSource.Desktop)).Ok);
            Assert.True(cs.Execute(new TakeCommand("take", CommandSource.Desktop)).Ok);
            var sessionB = b.Session(a.Identity.DeviceId);
            var sessionC = c.Session(a.Identity.DeviceId);
            Assert.NotNull(sessionB);
            Assert.NotNull(sessionC);
            await server.DisposeAsync();
            await Eventually(() => b.BrokerState != BrokerState.Online && c.BrokerState != BrokerState.Online);
            static long Frames(LanCameraNode node) => node.RemoteInputs().Single().Frames;
            var countB = Frames(b);
            var countC = Frames(c);
            Assert.True(bs.Execute(new SetPreviewCommand("edit", CommandSource.Remote, right)).Ok);
            await Eventually(() => Frames(b) >= countB + 30 && Frames(c) >= countC + 30);
            await using var restarted = await BrokerHost.StartAsync(new BrokerHostOptions
                { Certificate = cert, Config = config, Urls = [url] });
            await Eventually(() => a.BrokerState == BrokerState.Online && b.BrokerState == BrokerState.Online && c.BrokerState == BrokerState.Online);
            Assert.Same(sessionB, b.Session(a.Identity.DeviceId));
            Assert.Same(sessionC, c.Session(a.Identity.DeviceId));
            Assert.Equal(left.Layers.Single(), bs.Snapshot().Program.Layers.Single());
            Assert.Equal(right.Layers.Single(), cs.Snapshot().Program.Layers.Single());
            Assert.Equal("C", cs.Snapshot().Preview.Id);
            var second = a.LocalInput("test-2");
            for (var i = 0; i < 2; ++i)
            {
                var before = Frames(c);
                b.SetWanted([input, second, second]);
                await Eventually(() => b.RemoteInputs().Any(x => x.Input == second && x.Frames > 5));
                var requests = b.RemoteInputs().Single(x => x.Input == second).KeyframeRequests;
                b.NotifyResume();
                b.NotifyResume();
                await Eventually(() => b.RemoteInputs().Any(x => x.Input == second && x.KeyframeRequests > requests));
                await Eventually(() => a.Publications().Where(p => p.Key == second.CameraKey).Sum(p => p.Subscribers) == 1);
                // Simulate a single device disappearing during enumeration. Do not
                // physically disconnect USB or disturb the second subscriber.
                var missing = a.Sources.Find(second.CameraKey)!;
                missing.Present = false;
                a.Sources.SetAllowed(second.CameraKey, false);
                await Eventually(() => !b.PeerAdvertises(second) && missing.Users == 0 &&
                    b.RemoteInputs().Any(x => x.Input == second && !x.Receiving));
                var cWhileMissing = Frames(c);
                var bWhileMissing = b.RemoteInputs().Single(x => x.Input == input).Frames;
                await Eventually(() => Frames(c) > cWhileMissing + 5 &&
                    b.RemoteInputs().Single(x => x.Input == input).Frames > bWhileMissing + 5);
                missing.Present = true;
                a.Sources.SetAllowed(second.CameraKey, true);
                await Eventually(() => b.RemoteInputs().Any(x => x.Input == second && x.Receiving && x.Delivered > 5));
                await Eventually(() => a.Publications().Where(p => p.Key == second.CameraKey).Sum(p => p.Subscribers) == 1);
                b.SetWanted([input]);
                await Eventually(() => a.Publications().All(p => p.Key != second.CameraKey));
                await Eventually(() => Frames(c) > before && Frames(b) > countB);
                await Eventually(() => a.Sources.Find(second.CameraKey)!.Users == 0); // Publisher closes off the control thread.
                Assert.Same(sessionB, b.Session(a.Identity.DeviceId));
                Assert.Same(sessionC, c.Session(a.Identity.DeviceId));
            }
            if (runner is not null)
            {
                var full = Shot("full", 0, RectF.Full);
                Assert.True(bs.Execute(new SetPreviewCommand("full", CommandSource.Desktop, full)).Ok);
                Assert.True(bs.Execute(new TakeCommand("full-take", CommandSource.Desktop)).Ok);
                var start = new System.Diagnostics.ProcessStartInfo(runner, "--peer")
                    { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
                start.Environment["LCM_PEER_CHANNEL"] = channel;
                var tag = (Convert.ToUInt16(a.Identity.DeviceId[..4], 16) & 0xff00) | 1;
                start.Environment["LCM_PEER_TAG"] = tag.ToString(System.Globalization.CultureInfo.InvariantCulture);
                using var reader = System.Diagnostics.Process.Start(start)!;
                try
                {
                    await reader.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
                    var log = await reader.StandardOutput.ReadToEndAsync();
                    Assert.True(reader.ExitCode == 0, log);
                    Assert.Contains("peer.fresh", log, StringComparison.Ordinal);
                }
                finally { if (!reader.HasExited) reader.Kill(); }
            }
            var lastC = Frames(c);
            await sessionB.Connection.DisposeAsync();
            await Eventually(() => Frames(c) > lastC + 10 && b.Session(a.Identity.DeviceId) is { } replacement &&
                !ReferenceEquals(sessionB, replacement) && b.RemoteInputs().Single().Delivered > 5);
            Assert.Same(sessionC, c.Session(a.Identity.DeviceId));
            await Eventually(() => a.Publications().Where(p => p.Key == input.CameraKey).Sum(p => p.Subscribers) == 2);
        }
        finally { root.Delete(true); }
    }

    private static async Task Eventually(Func<bool> ready)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (!ready()) await Task.Delay(100, timeout.Token);
    }
}
