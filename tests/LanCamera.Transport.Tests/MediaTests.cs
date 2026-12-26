using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using Xunit.Abstractions;

namespace LanCamera.Transport.Tests;

public sealed class RepairBudgetTests
{
    [Theory]
    [InlineData(5, 32, 10, true)]
    [InlineData(4, 36, 9, false)]
    [InlineData(6, 30, 5, true)]
    [InlineData(5, 16, 4, true)]
    [InlineData(5, 16, 6, false)]
    [InlineData(8, 15, 2, false)]
    [InlineData(6, 31, 10, false)]
    [InlineData(8, 40, 19, false)]
    [InlineData(10, 90, 25, false)]
    public void Congestion_hint_requires_a_sustained_packet_train(int count, double span, double largest, bool expected)
        => Assert.Equal(expected, MediaReceiver.SlowTrain(count, span, largest));

    [Theory]
    [InlineData(23, 50, false)]
    [InlineData(40, 0, false)]
    [InlineData(40, 1000, false)]
    [InlineData(40, 200, true)]
    [InlineData(75, 1000, false)]
    [InlineData(76, 1000, true)]
    public void Burst_repair_respects_recent_delivery_rate_and_deadline(int missing, int rate, bool overrun)
        => Assert.Equal(overrun, MediaReceiver.RepairWouldOverrun(missing, rate, TimeSpan.FromMilliseconds(150)));
}

/// <summary>Sender → receiver over two loopback sockets with a synthetic 1080p30 H.264-like stream.</summary>
internal sealed class MediaLink : IDisposable
{
    public MediaLink(MediaSenderOptions? senderOptions = null, MediaReceiverOptions? receiverOptions = null)
    {
        SenderSocket = new MediaSocket(TestUtil.Loopback0, loopbackOnly: true);
        ReceiverSocket = new MediaSocket(TestUtil.Loopback0, loopbackOnly: true);
        Key = MediaKey.Generate(1);
        Sender = new MediaSender(SenderSocket, ReceiverSocket.LocalEndPoint, Key, senderOptions);
        Receiver = new MediaReceiver(ReceiverSocket, SenderSocket.LocalEndPoint, Key, receiverOptions);
        Receiver.FrameReceived += f =>
        {
            var now = Stopwatch.GetTimestamp();
            Received.Enqueue((f, now));
        };
        Sender.KeyframeRequested += () => Volatile.Write(ref _keyframeRequested, 1);
    }

    private int _keyframeRequested;

    public MediaSocket SenderSocket { get; }

    public MediaSocket ReceiverSocket { get; }

    public MediaKey Key { get; }

    public MediaSender Sender { get; }

    public MediaReceiver Receiver { get; }

    public ConcurrentQueue<(ReceivedFrame Frame, long At)> Received { get; } = new();

    public ConcurrentDictionary<long, (byte[] Data, long SentAt, bool Key)> Sent { get; } = new();

    public long KeyframesSent;

    /// <summary>Sends 30 fps for <paramref name="duration"/>: keyframes 200 KB (first, every 2 s, and on PLI), others 15–60 KB.</summary>
    public async Task StreamAsync(TimeSpan duration, int startSequence = 0, Action<long>? onFrame = null)
    {
        var random = new Random(startSequence + 7);
        var start = Stopwatch.GetTimestamp();
        var frameTicks = Stopwatch.Frequency / 30;
        var count = (int)(duration.TotalSeconds * 30);
        for (var i = 0; i < count; i++)
        {
            var due = start + (i * frameTicks);
            while (Stopwatch.GetTimestamp() < due)
            {
                var remainingMs = (due - Stopwatch.GetTimestamp()) * 1000 / Stopwatch.Frequency;
                if (remainingMs > 2)
                {
                    await Task.Delay((int)remainingMs - 1);
                }
                else
                {
                    Thread.SpinWait(100);
                }
            }
            var sequence = startSequence + i;
            var key = i == 0 || i % 60 == 0 || Interlocked.Exchange(ref _keyframeRequested, 0) == 1;
            var data = new byte[key ? 200_000 : random.Next(15_000, 60_000)];
            random.NextBytes(data);
            var now = Stopwatch.GetTimestamp();
            Sent[sequence] = (data, now, key);
            if (key)
            {
                KeyframesSent++;
            }
            Sender.SendFrame(data, (long)(now * 1e7 / Stopwatch.Frequency), sequence, key);
            onFrame?.Invoke(sequence);
        }
    }

    public List<(ReceivedFrame Frame, long At)> Drain() => [.. Received];

    public void Dispose()
    {
        Sender.Dispose();
        Receiver.Dispose();
        SenderSocket.Dispose();
        ReceiverSocket.Dispose();
    }
}

public class MediaTests(ITestOutputHelper output)
{
    [Fact]
    public async Task Time_spent_before_sending_is_told_and_is_not_taken_for_a_queue_on_the_path()
    {
        using var link = new MediaLink();
        static long Now() => (long)(Stopwatch.GetTimestamp() * 1e7 / Stopwatch.Frequency);
        var trend = new LanCamera.Core.TransitTrend();
        var asCaptured = new LanCamera.Core.TransitTrend();
        async Task Frames(int first, int count, int oldMs)
        {
            for (var i = first; i < first + count; i++)
            {
                link.Sender.SendFrame([1, 2, 3], Now() - oldMs * 10_000L, i, i == 0);
                await Task.Delay(20);
            }
            var limit = Stopwatch.StartNew();
            while (link.Drain().Count < first + count && limit.Elapsed < TimeSpan.FromSeconds(3)) await Task.Delay(5);
            foreach (var (f, at) in link.Drain().Skip(first))
            {
                var arrival = (long)(at * 1e7 / Stopwatch.Frequency);
                trend.Record(f.Sent100ns, arrival);
                asCaptured.Record(f.Capture100ns, arrival);
                Assert.InRange(f.Sent100ns - f.Capture100ns, (oldMs - 2) * 10_000L, (oldMs + 60) * 10_000L);
            }
        }
        await Frames(0, 5, 40);
        Assert.False(trend.Sample());
        Assert.False(asCaptured.Sample());
        await Frames(5, 8, 240); // a new encoder starts: 200 ms more before the network is reached
        Assert.True(asCaptured.Sample()); // what lowered the picture for nothing up to v0.1.11
        Assert.False(trend.Sample());
    }

    [Fact]
    public async Task Recovery_ignores_late_nacks_but_repairs_new_frames()
    {
        using var link = new MediaLink(new MediaSenderOptions { Pacing = false },
            new MediaReceiverOptions { FrameDeadline = TimeSpan.FromSeconds(2) });
        var limit = TimeSpan.FromSeconds(3);
        void Send(int sequence, bool keyframe = false) => link.Sender.SendFrame([1], sequence * 333333L, sequence, keyframe);
        Send(1, true);
        await ControlTests.WaitUntil(() => link.Received.Count == 1, limit);
        link.SenderSocket.SendImpairment = new ImpairmentOptions { Blackout = true };
        Send(2);
        link.Sender.RetirePreviousFrames();
        link.SenderSocket.SendImpairment = null;
        Send(3);
        await ControlTests.WaitUntil(() => link.Sender.Stats.NacksReceived > 0, limit);
        Assert.Equal(0, link.Sender.Stats.PacketsRetransmitted);
        Send(4, true);
        await ControlTests.WaitUntil(() => link.Received.Any(f => f.Frame.Sequence == 4), limit);
        link.SenderSocket.SendImpairment = new ImpairmentOptions { Blackout = true };
        Send(5);
        link.SenderSocket.SendImpairment = null;
        Send(6);
        await ControlTests.WaitUntil(() => link.Received.Any(f => f.Frame.Sequence == 6), limit);
        Assert.True(link.Sender.Stats.PacketsRetransmitted > 0);
        Assert.Equal(new long[] { 1, 4, 5, 6 }, link.Received.Select(f => f.Frame.Sequence));
    }

    [Fact]
    public async Task A_small_frame_does_not_overtake_the_paced_packets_of_a_large_one()
    {
        // A dark or still picture: a keyframe of many packets, then frames of a single packet right behind it.
        using var link = new MediaLink();
        var sequence = 0;
        for (var round = 0; round < 20; round++)
        {
            link.Sender.SendFrame(new byte[24_000], ++sequence * 333333L, sequence, true);
            for (var i = 0; i < 3; i++) link.Sender.SendFrame([1], ++sequence * 333333L, sequence, false);
            await Task.Delay(20);
        }
        await ControlTests.WaitUntil(() => link.Received.Count == sequence, TimeSpan.FromSeconds(3));
        var stats = link.Receiver.Stats;
        output.WriteLine($"METRIC overtaking: lost={stats.PacketsLost} of {stats.PacketsReceived} retransmits={link.Sender.Stats.PacketsRetransmitted}");
        Assert.Equal(Enumerable.Range(1, sequence).Select(i => (long)i), link.Received.Select(f => f.Frame.Sequence));
        Assert.Equal(0, stats.PacketsLost);
    }

    private static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

    private static (double Median, double P95, double Max) Latency(MediaLink link, List<(ReceivedFrame Frame, long At)> frames)
    {
        var latencies = frames.Select(f => Ms(f.At - link.Sent[f.Frame.Sequence].SentAt)).Order().ToArray();
        if (latencies.Length == 0)
        {
            return (double.NaN, double.NaN, double.NaN);
        }
        return (latencies[latencies.Length / 2], latencies[(int)(latencies.Length * 0.95)], latencies[^1]);
    }

    private static void AssertOrderedAndIntact(MediaLink link, List<(ReceivedFrame Frame, long At)> frames)
    {
        for (var i = 0; i < frames.Count; i++)
        {
            var f = frames[i].Frame;
            if (i > 0)
            {
                Assert.True(f.Sequence > frames[i - 1].Frame.Sequence, $"order: {frames[i - 1].Frame.Sequence} then {f.Sequence}");
            }
            var sent = link.Sent[f.Sequence];
            Assert.Equal(sent.Key, f.Keyframe);
            Assert.True(sent.Data.AsSpan().SequenceEqual(f.Data), $"frame {f.Sequence} differs");
        }
    }

    [Fact]
    public async Task Clean_link_delivers_every_frame_in_order_byte_exact()
    {
        using var link = new MediaLink();
        await link.StreamAsync(TimeSpan.FromSeconds(3));
        await ControlTests.WaitUntil(() => link.Received.Count == link.Sent.Count, TimeSpan.FromSeconds(2));
        var frames = link.Drain();
        Assert.Equal(90, frames.Count);
        AssertOrderedAndIntact(link, frames);
        Assert.Equal(Enumerable.Range(0, 90).Select(i => (long)i), frames.Select(f => f.Frame.Sequence));
        var (median, p95, max) = Latency(link, frames);
        var rs = link.Receiver.Stats;
        var ss = link.Sender.Stats;
        var bitrate = link.Sent.Values.Sum(s => (long)s.Data.Length) * 8 / 3.0 / 1e6;
        output.WriteLine($"METRIC clean: frames={frames.Count} bitrate_mbps={bitrate:F1} latency_ms median={median:F2} p95={p95:F2} max={max:F2} packets={ss.PacketsSent} retransmits={ss.PacketsRetransmitted} lost={rs.PacketsLost}");
        Assert.Equal(0, rs.FramesDropped);
        Assert.Equal(0, rs.DecryptFailures);
        Assert.True(p95 < 30, $"p95 {p95}");
        await ControlTests.WaitUntil(() => link.Sender.Stats.ReportsReceived > 0 && link.Sender.RoundTripTime is not null, TimeSpan.FromSeconds(2));
        output.WriteLine($"METRIC clean: media_rtt_ms={link.Sender.RoundTripTime!.Value.TotalMilliseconds:F2}");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Loss_5_percent_and_jitter_10ms_is_repaired_by_nack(bool pacing)
    {
        using var link = new MediaLink(new MediaSenderOptions { Pacing = pacing });
        var impairment = new ImpairmentOptions { LossRate = 0.05, Jitter = TimeSpan.FromMilliseconds(10), Seed = 42 };
        link.SenderSocket.SendImpairment = impairment;
        link.ReceiverSocket.SendImpairment = impairment with { Seed = 43 };
        var reports = new ConcurrentQueue<ReceiverReport>();
        link.Sender.ReportReceived += reports.Enqueue;
        await link.StreamAsync(TimeSpan.FromSeconds(3));
        await Task.Delay(400);
        var frames = link.Drain();
        AssertOrderedAndIntact(link, frames);
        var rs = link.Receiver.Stats;
        var ss = link.Sender.Stats;
        var (median, p95, max) = Latency(link, frames);
        var delivery = frames.Count / (double)link.Sent.Count;
        var recovery = rs.PacketsLost == 0 ? 1 : rs.PacketsRecovered / (double)rs.PacketsLost;
        var activeReports = reports.Where(r => r.ReceivedBitrateBps > 1_000_000).ToList();
        var lastReport = activeReports.Count == 0 ? null : activeReports[activeReports.Count / 2];
        output.WriteLine($"METRIC loss5_jitter10 pacing={pacing}: delivered={frames.Count}/{link.Sent.Count} ({delivery:P1}) latency_ms median={median:F1} p95={p95:F1} max={max:F1}");
        output.WriteLine($"METRIC loss5_jitter10 pacing={pacing}: packets_lost={rs.PacketsLost} recovered={rs.PacketsRecovered} ({recovery:P1}) unrecovered={rs.PacketsUnrecovered} nacks={rs.NacksSent} retransmits={ss.PacketsRetransmitted} dropped_frames={rs.FramesDropped} discarded={rs.FramesDiscarded} plis={rs.KeyframeRequestsSent} keyframes_sent={link.KeyframesSent}");
        output.WriteLine($"METRIC loss5_jitter10 pacing={pacing}: median report fraction_lost={lastReport?.FractionLost:P1} jitter_ms={lastReport?.Jitter.TotalMilliseconds:F1} rtt_ms={link.Sender.RoundTripTime?.TotalMilliseconds:F1} reports={reports.Count}");
        Assert.True(delivery >= 0.9, $"delivery {delivery:P1}");
        Assert.True(recovery >= 0.9, $"recovery {recovery:P1}");
        Assert.True(p95 < 150, $"p95 {p95}");
        Assert.True(ss.PacketsRetransmitted > 0);
        Assert.NotNull(lastReport);
        Assert.InRange(lastReport!.FractionLost, 0.01, 0.12);
    }

    [Fact]
    public async Task Two_second_blackout_recovers_via_keyframe_request_within_3_seconds()
    {
        using var link = new MediaLink();
        long restoredAt = 0;
        var streaming = link.StreamAsync(TimeSpan.FromSeconds(4.5), onFrame: seq =>
        {
            if (seq == 30)
            {
                link.SenderSocket.SendImpairment = new ImpairmentOptions { Blackout = true };
                link.ReceiverSocket.SendImpairment = new ImpairmentOptions { Blackout = true };
            }
            else if (seq == 90)
            {
                link.SenderSocket.SendImpairment = null;
                link.ReceiverSocket.SendImpairment = null;
                Volatile.Write(ref restoredAt, Stopwatch.GetTimestamp());
            }
        });
        await streaming;
        await Task.Delay(300);
        var frames = link.Drain();
        AssertOrderedAndIntact(link, frames);
        var restored = Volatile.Read(ref restoredAt);
        var after = frames.Where(f => f.At > restored).ToList();
        Assert.NotEmpty(after);
        var first = after[0];
        var recoveryMs = Ms(first.At - restored);
        var rs = link.Receiver.Stats;
        output.WriteLine($"METRIC blackout2s: recovery_ms={recoveryMs:F0} first_frame_after={first.Frame.Sequence} keyframe={first.Frame.Keyframe} plis={rs.KeyframeRequestsSent} sender_pli={link.Sender.Stats.KeyframeRequestsReceived} delivered={frames.Count}/{link.Sent.Count} dropped={rs.FramesDropped} discarded={rs.FramesDiscarded}");
        Assert.True(first.Frame.Keyframe, "decoding resumes on a keyframe");
        Assert.True(recoveryMs <= 3000, $"recovery {recoveryMs} ms");
        Assert.True(link.Sender.Stats.KeyframeRequestsReceived > 0);
        // After recovery the stream continues to the end.
        Assert.Contains(frames, f => f.Frame.Sequence >= 130);
    }

    [Fact]
    public async Task Bandwidth_cap_causes_loss_reports_and_controller_reduces_bitrate()
    {
        using var link = new MediaLink();
        link.SenderSocket.SendImpairment = new ImpairmentOptions { BandwidthKbps = 3000, MaxQueueDelay = TimeSpan.FromMilliseconds(100) };
        var kbps = 8000;
        var trace = new List<int>();
        link.Sender.ReportReceived += r =>
        {
            lock (trace)
            {
                kbps = BitrateController.Next(kbps, r, 8000);
                trace.Add(kbps);
            }
        };
        await link.StreamAsync(TimeSpan.FromSeconds(1.5));
        lock (trace)
        {
            output.WriteLine($"METRIC bandwidth_cap_3mbps: controller_trace_kbps={string.Join(",", trace)}");
            Assert.NotEmpty(trace);
            Assert.True(trace.Min() < 8000);
        }
    }

    [Fact]
    public async Task Late_joiner_waits_for_keyframe_and_requests_one()
    {
        using var link = new MediaLink(new MediaSenderOptions { Pacing = false });
        // Lose the first keyframe entirely.
        link.SenderSocket.SendImpairment = new ImpairmentOptions { Blackout = true };
        var streaming = link.StreamAsync(TimeSpan.FromSeconds(1.5), onFrame: seq =>
        {
            if (seq == 0)
            {
                link.SenderSocket.SendImpairment = null;
            }
        });
        await streaming;
        await Task.Delay(200);
        var frames = link.Drain();
        AssertOrderedAndIntact(link, frames);
        Assert.NotEmpty(frames);
        Assert.True(frames[0].Frame.Keyframe);
        Assert.True(frames[0].Frame.Sequence > 0);
        Assert.True(link.Receiver.Stats.KeyframeRequestsSent > 0);
        Assert.True(link.Receiver.Stats.FramesDiscarded > 0);
        output.WriteLine($"METRIC late_join: first_keyframe_seq={frames[0].Frame.Sequence}");
    }
}
