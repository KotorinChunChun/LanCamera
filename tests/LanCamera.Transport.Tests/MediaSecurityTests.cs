using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace LanCamera.Transport.Tests;

/// <summary>UDP relay between a sender and a receiver that lets the test tamper with, replay or inject media datagrams.</summary>
internal sealed class UdpRelay : IDisposable
{
    private readonly Socket _socket = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
    private readonly Thread _thread;
    private volatile bool _stopped;

    public UdpRelay()
    {
        _socket.IOControl(-1744830452, [0, 0, 0, 0], null);
        _socket.Bind(TestUtil.Loopback0);
        EndPoint = (IPEndPoint)_socket.LocalEndPoint!;
        _thread = new Thread(Run) { IsBackground = true };
        _thread.Start();
    }

    public IPEndPoint EndPoint { get; }

    public IPEndPoint? Receiver { get; set; }

    public IPEndPoint? Sender { get; set; }

    /// <summary>Maps one datagram towards the receiver into zero or more datagrams to forward.</summary>
    public Func<byte[], IEnumerable<byte[]>> TowardsReceiver { get; set; } = d => [d];

    public List<byte[]> Forwarded { get; } = [];

    public void Inject(byte[] datagram) => _socket.SendTo(datagram, Receiver!);

    public void Dispose()
    {
        _stopped = true;
        _socket.Dispose();
        _thread.Join(1000);
    }

    private void Run()
    {
        var buffer = new byte[2048];
        EndPoint from = new IPEndPoint(IPAddress.Any, 0);
        while (!_stopped)
        {
            int n;
            try
            {
                n = _socket.ReceiveFrom(buffer, ref from);
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
                if (_stopped)
                {
                    return;
                }
                continue;
            }
            var datagram = buffer.AsSpan(0, n).ToArray();
            if (from.Equals(Receiver))
            {
                if (Sender is not null)
                {
                    _socket.SendTo(datagram, Sender);
                }
                continue;
            }
            foreach (var d in TowardsReceiver(datagram))
            {
                lock (Forwarded)
                {
                    Forwarded.Add(d);
                }
                _socket.SendTo(d, Receiver!);
            }
        }
    }
}

public class MediaSecurityTests
{
    private sealed class Rig : IDisposable
    {
        public Rig()
        {
            Relay = new UdpRelay();
            SenderSocket = new MediaSocket(TestUtil.Loopback0, true);
            ReceiverSocket = new MediaSocket(TestUtil.Loopback0, true);
            Relay.Receiver = ReceiverSocket.LocalEndPoint;
            Relay.Sender = SenderSocket.LocalEndPoint;
            Key = MediaKey.Generate(5);
            Sender = new MediaSender(SenderSocket, Relay.EndPoint, Key, new MediaSenderOptions { Pacing = false });
            Receiver = new MediaReceiver(ReceiverSocket, Relay.EndPoint, Key);
            Receiver.FrameReceived += f =>
            {
                lock (Frames)
                {
                    Frames.Add(f);
                }
            };
        }

        public UdpRelay Relay { get; }

        public MediaSocket SenderSocket { get; }

        public MediaSocket ReceiverSocket { get; }

        public MediaKey Key { get; }

        public MediaSender Sender { get; }

        public MediaReceiver Receiver { get; }

        public List<ReceivedFrame> Frames { get; } = [];

        public static byte[][] SendFrames(MediaSender sender, int count, int size = 5000)
        {
            var random = new Random(count);
            var sent = new byte[count][];
            for (var i = 0; i < count; i++)
            {
                sent[i] = new byte[size];
                random.NextBytes(sent[i]);
                sender.SendFrame(sent[i], i, i, keyframe: i == 0);
                Thread.Sleep(5);
            }
            return sent;
        }

        public void Dispose()
        {
            Sender.Dispose();
            Receiver.Dispose();
            SenderSocket.Dispose();
            ReceiverSocket.Dispose();
            Relay.Dispose();
        }
    }

    [Fact]
    public async Task Tampered_packets_fail_authentication_and_are_repaired_by_retransmission()
    {
        using var rig = new Rig();
        var n = 0;
        rig.Relay.TowardsReceiver = d =>
        {
            if ((d[0] & 0x0F) != 1)
            {
                return [d];
            }
            n++;
            if (n == 3 || n == 8)
            {
                var t = (byte[])d.Clone();
                if (n == 3)
                {
                    t[60] ^= 0x01; // ciphertext
                }
                else
                {
                    t[35] ^= 0x80; // capture time in the header (associated data)
                }
                return [t];
            }
            return [d];
        };
        var sent = Rig.SendFrames(rig.Sender, 10);
        await ControlTests.WaitUntil(() => rig.Frames.Count == 10, TimeSpan.FromSeconds(3));
        Assert.Equal(2, rig.Receiver.Stats.DecryptFailures);
        for (var i = 0; i < 10; i++)
        {
            Assert.Equal(sent[i], rig.Frames[i].Data);
            Assert.Equal(i, rig.Frames[i].Capture100ns);
        }
        Assert.True(rig.Receiver.Stats.PacketsRecovered >= 2);
    }

    [Fact]
    public async Task Replayed_packets_are_rejected_and_frames_are_delivered_once()
    {
        using var rig = new Rig();
        rig.Relay.TowardsReceiver = d => (d[0] & 0x0F) == 1 ? [d, d] : [d];
        Rig.SendFrames(rig.Sender, 10);
        await ControlTests.WaitUntil(() => rig.Frames.Count == 10, TimeSpan.FromSeconds(3));
        // Every forwarded copy is either accepted once or rejected as a replay. Waiting for
        // that balance (instead of a fixed delay) also covers retransmissions: when the
        // relay thread is delayed the receiver may NACK a packet that is still on its way,
        // and both copies of the retransmission are then replays of an accepted packet.
        int ForwardedMedia()
        {
            lock (rig.Relay.Forwarded)
            {
                return rig.Relay.Forwarded.Count(d => (d[0] & 0x0F) == 1);
            }
        }
        await ControlTests.WaitUntil(() =>
        {
            var s = rig.Receiver.Stats;
            return s.PacketsReceived + s.ReplayRejected == ForwardedMedia();
        }, TimeSpan.FromSeconds(3));
        var stats = rig.Receiver.Stats;
        Assert.Equal(10, rig.Frames.Count);
        Assert.True(stats.ReplayRejected >= stats.PacketsReceived, $"replays {stats.ReplayRejected} < accepted {stats.PacketsReceived}");
        Assert.Equal(0, stats.DecryptFailures + stats.Malformed + stats.UnexpectedSource);

        // A packet from far outside the replay window is rejected too.
        byte[] first;
        lock (rig.Relay.Forwarded)
        {
            first = rig.Relay.Forwarded.First(d => (d[0] & 0x0F) == 1);
        }
        rig.Relay.TowardsReceiver = d => [d];
        Rig.SendFrames(rig.Sender, 30, size: 50_000); // > 1024 packets
        var before = rig.Receiver.Stats.ReplayRejected;
        rig.Relay.Inject(first);
        await ControlTests.WaitUntil(() => rig.Receiver.Stats.ReplayRejected == before + 1, TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task Wrong_key_wrong_generation_and_wrong_source_are_dropped_and_counted()
    {
        using var rig = new Rig();
        using var rogueSocket = new MediaSocket(TestUtil.Loopback0, true);
        // Same SSRC, different key, via the legitimate path.
        using (var rogue = new MediaSender(rogueSocket, rig.Relay.EndPoint, rig.Key with { Key16 = MediaKey.Generate(5).Key16 }, new MediaSenderOptions { Pacing = false }))
        {
            Rig.SendFrames(rogue, 3);
        }
        await ControlTests.WaitUntil(() => rig.Receiver.Stats.DecryptFailures >= 3, TimeSpan.FromSeconds(2));
        // Same SSRC and key, next generation.
        using (var rogue = new MediaSender(rogueSocket, rig.Relay.EndPoint, rig.Key with { Generation = 6 }, new MediaSenderOptions { Pacing = false }))
        {
            Rig.SendFrames(rogue, 3);
        }
        await ControlTests.WaitUntil(() => rig.Receiver.Stats.WrongGeneration >= 3, TimeSpan.FromSeconds(2));
        // Correct key but from an unexpected address (bypassing the relay).
        using (var rogue = new MediaSender(rogueSocket, rig.ReceiverSocket.LocalEndPoint, rig.Key, new MediaSenderOptions { Pacing = false }))
        {
            Rig.SendFrames(rogue, 3);
        }
        await ControlTests.WaitUntil(() => rig.Receiver.Stats.UnexpectedSource >= 3, TimeSpan.FromSeconds(2));
        // Unknown SSRC never reaches a receiver.
        var unknownBefore = rig.ReceiverSocket.Stats.UnknownStream;
        using (var rogue = new MediaSender(rogueSocket, rig.Relay.EndPoint, MediaKey.Generate(5), new MediaSenderOptions { Pacing = false }))
        {
            Rig.SendFrames(rogue, 2);
        }
        await ControlTests.WaitUntil(() => rig.ReceiverSocket.Stats.UnknownStream >= unknownBefore + 2, TimeSpan.FromSeconds(2));
        lock (rig.Frames)
        {
            Assert.Empty(rig.Frames);
        }
        Assert.Equal(0, rig.Receiver.Stats.PacketsReceived);

        // The legitimate stream still works afterwards.
        Rig.SendFrames(rig.Sender, 5);
        await ControlTests.WaitUntil(() => rig.Frames.Count == 5, TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task Sender_ignores_feedback_from_other_endpoints_and_forged_feedback()
    {
        using var rig = new Rig();
        var requests = 0;
        rig.Sender.KeyframeRequested += () => Interlocked.Increment(ref requests);
        Rig.SendFrames(rig.Sender, 2);
        await ControlTests.WaitUntil(() => rig.Frames.Count == 2, TimeSpan.FromSeconds(2));

        // A genuine, correctly encrypted PLI, but sent directly (not from the receiver's path).
        using var rogueSocket = new MediaSocket(TestUtil.Loopback0, true);
        using (var rogueReceiver = new MediaReceiver(rogueSocket, rig.SenderSocket.LocalEndPoint, rig.Key))
        {
            rogueReceiver.RequestKeyframe();
        }
        // Garbage with the right SSRC from a raw socket.
        using (var raw = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
        {
            var forged = new byte[60];
            forged[0] = 0x13;
            forged[1] = 2;
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(forged.AsSpan(4), rig.Key.Ssrc);
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(forged.AsSpan(8), rig.Key.Generation);
            raw.Send(forged, forged.Length, rig.SenderSocket.LocalEndPoint);
        }
        await ControlTests.WaitUntil(() => rig.Sender.Stats.FeedbackRejected >= 2, TimeSpan.FromSeconds(2));
        Assert.Equal(0, Volatile.Read(ref requests));

        // The real receiver's request is honoured.
        // The receiver's 100 ms rate-limit window starts inside the first RequestKeyframe,
        // so a stopwatch started before it bounds the window from above.
        var sinceFirst = Stopwatch.StartNew();
        rig.Receiver.RequestKeyframe();
        var sent = rig.Receiver.Stats.KeyframeRequestsSent;
        rig.Receiver.RequestKeyframe(); // rate-limited (100 ms)
        var limited = rig.Receiver.Stats.KeyframeRequestsSent == sent;
        if (sinceFirst.ElapsedMilliseconds < 100)
        {
            // Checked where the limit is applied (nothing is sent), not by waiting for the network.
            Assert.True(limited);
        }
        await ControlTests.WaitUntil(() => Volatile.Read(ref requests) >= 1, TimeSpan.FromSeconds(2));
        if (limited)
        {
            Assert.Equal(1, Volatile.Read(ref requests)); // only one PLI was ever sent
        }
    }

    [Fact]
    public void Index_extension_and_replay_window()
    {
        Assert.Equal(5, MediaWire.Extend32(-1, 5));
        Assert.Equal((1L << 32) + 3, MediaWire.Extend32(uint.MaxValue - 2, 3));
        Assert.Equal(uint.MaxValue - 1, MediaWire.Extend32((1L << 32) + 3, uint.MaxValue - 1));
        Assert.Equal(100, MediaWire.Extend32(120, 100));

        var w = new ReplayWindow();
        Assert.False(w.IsReplayOrTooOld(10));
        w.Accept(10);
        Assert.True(w.IsReplayOrTooOld(10));
        Assert.False(w.IsReplayOrTooOld(9));
        w.Accept(9);
        Assert.True(w.IsReplayOrTooOld(9));
        w.Accept(10 + ReplayWindow.Size);
        Assert.True(w.IsReplayOrTooOld(10)); // too old
        Assert.False(w.IsReplayOrTooOld(11 + 1));
        w.Accept(5000);
        Assert.False(w.IsReplayOrTooOld(4990));
        Assert.True(w.IsReplayOrTooOld(5000));
        Assert.True(w.IsReplayOrTooOld(-1));
    }

    [Fact]
    public void Nonces_are_unique_across_streams_indices_and_domains()
    {
        var salt = new byte[12];
        var seen = new HashSet<string>();
        Span<byte> nonce = stackalloc byte[12];
        foreach (var ssrc in new uint[] { 1, 2 })
        {
            foreach (var index in new ulong[] { 0, 1, (ulong)MediaWire.SenderControlDomain, MediaWire.FeedbackDomain })
            {
                MediaWire.Nonce(salt, ssrc, index, nonce);
                Assert.True(seen.Add(Convert.ToHexString(nonce)));
            }
        }
    }
}
