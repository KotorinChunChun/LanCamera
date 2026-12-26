using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;

namespace LanCamera.Transport;

public sealed class MediaSenderOptions
{
    /// <summary>Maximum encrypted payload bytes per datagram (datagram = 48 header + payload + 16 tag).</summary>
    public int MaxPayload { get; init; } = 1200;

    /// <summary>How long sent packets are kept for NACK retransmission.</summary>
    public TimeSpan RetransmitHistory { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>Spread each frame's packets over <see cref="PacingWindow"/> to avoid Wi-Fi burst loss.</summary>
    public bool Pacing { get; init; } = true;

    public TimeSpan PacingWindow { get; init; } = TimeSpan.FromMilliseconds(5);

    public TimeSpan SenderReportInterval { get; init; } = TimeSpan.FromMilliseconds(250);
}

/// <summary>Feedback from the receiver. <see cref="RoundTripTime"/> is computed by the sender.</summary>
public sealed record ReceiverReport(
    double FractionLost,
    long CumulativeLost,
    TimeSpan Jitter,
    long ReceivedBitrateBps,
    TimeSpan? RoundTripTime,
    long HighestPacketIndex,
    long FramesDelivered,
    long FramesDropped);

public readonly record struct MediaSenderStats(
    long FramesSent,
    long PacketsSent,
    long BytesSent,
    long PacketsRetransmitted,
    long NacksReceived,
    long NackedPacketsMissingFromHistory,
    long KeyframeRequestsReceived,
    long ReportsReceived,
    long FeedbackRejected);

/// <summary>
/// Sends encrypted, fragmented access units to one receiver and serves NACK retransmissions from its history.
/// Feedback from any endpoint other than the configured remote, or that fails authentication, is ignored.
/// </summary>
public sealed class MediaSender : IDisposable, IMediaEndpoint
{
    private const int HistorySlots = 1 << 15;
    private readonly MediaSocket _socket;
    private readonly SocketAddress _remote;
    private readonly MediaKey _key;
    private readonly MediaSenderOptions _options;
    private readonly AesGcm _sendAead;
    private readonly AesGcm _feedbackAead;
    private readonly object _gate = new();
    private readonly object _feedbackGate = new();
    private readonly HistoryEntry[] _history = new HistoryEntry[HistorySlots];
    private readonly ReplayWindow _feedbackReplay = new();
    private readonly Action<long> _ticker;
    private readonly long _historyTicks;
    private long _nextIndex;
    private long _retransmitFloor;
    private long _nextFrameId;
    private long _nextControlIndex;
    private long _pacerNext;
    private int _queued; // packets handed to the scheduler and not sent yet
    private long _nextReportDue;
    private long _framesSent, _packetsSent, _bytesSent, _retransmitted, _nacks, _missingHistory, _plis, _reports, _rejected;
    private long _rttTicks = -1;
    private bool _pacing;
    private bool _disposed;

    public MediaSender(MediaSocket socket, IPEndPoint remote, MediaKey key, MediaSenderOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(socket);
        ArgumentNullException.ThrowIfNull(remote);
        ArgumentNullException.ThrowIfNull(key);
        key.Validate();
        _options = options ?? new MediaSenderOptions();
        if (_options.MaxPayload is < 64 or > MediaWire.MaxDatagram - MediaWire.MediaHeaderSize - MediaWire.TagSize)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "MaxPayload is out of range.");
        }
        _socket = socket;
        _remote = socket.ToSocketAddress(remote);
        _key = key;
        _pacing = _options.Pacing;
        _historyTicks = MediaSocket.ToTicks(_options.RetransmitHistory);
        _sendAead = new AesGcm(key.Key16, MediaWire.TagSize);
        _feedbackAead = new AesGcm(key.Key16, MediaWire.TagSize);
        socket.RegisterSender(key.Ssrc, this);
        _ticker = OnTick;
        socket.Scheduler.AddTicker(_ticker);
    }

    /// <summary>Raised (on the socket's receive thread) when the receiver asks for a keyframe (PLI).</summary>
    public event Action? KeyframeRequested;

    /// <summary>Raised (on the socket's receive thread) for each receiver report.</summary>
    public event Action<ReceiverReport>? ReportReceived;

    public uint Ssrc => _key.Ssrc;

    public int Generation => _key.Generation;

    public bool Pacing
    {
        get => Volatile.Read(ref _pacing);
        set => Volatile.Write(ref _pacing, value);
    }

    public TimeSpan? RoundTripTime
    {
        get
        {
            var t = Interlocked.Read(ref _rttTicks);
            return t < 0 ? null : TimeSpan.FromSeconds((double)t / Stopwatch.Frequency);
        }
    }

    public MediaSenderStats Stats => new(
        Interlocked.Read(ref _framesSent), Interlocked.Read(ref _packetsSent), Interlocked.Read(ref _bytesSent),
        Interlocked.Read(ref _retransmitted), Interlocked.Read(ref _nacks), Interlocked.Read(ref _missingHistory),
        Interlocked.Read(ref _plis), Interlocked.Read(ref _reports), Interlocked.Read(ref _rejected));

    /// <summary>
    /// Fragments, encrypts and sends one access unit. Thread-safe; frames are sent in call order.
    /// </summary>
    public void SendFrame(ReadOnlySpan<byte> accessUnit, long capture100ns, long sequence, bool keyframe)
    {
        var maxPayload = _options.MaxPayload;
        var count = Math.Max(1, (accessUnit.Length + maxPayload - 1) / maxPayload);
        if (count > ushort.MaxValue || accessUnit.Length > 64 * 1024 * 1024)
        {
            throw new ArgumentException("The access unit is too large.", nameof(accessUnit));
        }
        Span<byte> nonce = stackalloc byte[12];
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var frameId = _nextFrameId++;
            var now = Stopwatch.GetTimestamp();
            // Every frame waits behind the packets still queued: a frame of one packet (dark or still picture) that
            // overtook a keyframe would look like the loss of all its remaining packets.
            var start = Math.Max(now, _pacerNext);
            // Read by the receiver to tell a queue on the path from work done here (encoder start, older cameras in a mix).
            var age = capture100ns <= 0 ? -1 : (long)(now * (1e7 / Stopwatch.Frequency) - capture100ns) / 10_000;
            var told = age is >= 0 and < ushort.MaxValue ? (ushort)(age + 1) : (ushort)0;
            var backlog = start - now > MediaSocket.ToTicks(TimeSpan.FromMilliseconds(50));
            var spacing = Pacing && count > 1 && !backlog ? MediaSocket.ToTicks(_options.PacingWindow) / count : 0;

            for (var i = 0; i < count; i++)
            {
                var offset = i * maxPayload;
                var length = Math.Min(maxPayload, accessUnit.Length - offset);
                var index = _nextIndex++;
                var packet = new byte[MediaWire.MediaHeaderSize + length + MediaWire.TagSize];
                var header = packet.AsSpan(0, MediaWire.MediaHeaderSize);
                header[0] = MediaWire.MakeTypeByte(MediaWire.TypeMedia);
                header[1] = keyframe ? MediaWire.FlagKeyframe : (byte)0;
                BinaryPrimitives.WriteUInt16BigEndian(header[2..], told);
                BinaryPrimitives.WriteUInt32BigEndian(header[4..], _key.Ssrc);
                BinaryPrimitives.WriteInt32BigEndian(header[8..], _key.Generation);
                BinaryPrimitives.WriteUInt32BigEndian(header[12..], (uint)index);
                BinaryPrimitives.WriteUInt32BigEndian(header[16..], (uint)frameId);
                BinaryPrimitives.WriteUInt16BigEndian(header[20..], (ushort)i);
                BinaryPrimitives.WriteUInt16BigEndian(header[22..], (ushort)count);
                BinaryPrimitives.WriteUInt32BigEndian(header[24..], (uint)accessUnit.Length);
                BinaryPrimitives.WriteUInt32BigEndian(header[28..], (uint)offset);
                BinaryPrimitives.WriteInt64BigEndian(header[32..], capture100ns);
                BinaryPrimitives.WriteInt64BigEndian(header[40..], sequence);
                MediaWire.Nonce(_key.Salt12, _key.Ssrc, (ulong)index, nonce);
                _sendAead.Encrypt(nonce, accessUnit.Slice(offset, length),
                    packet.AsSpan(MediaWire.MediaHeaderSize, length), packet.AsSpan(MediaWire.MediaHeaderSize + length), header);

                ref var slot = ref _history[index & (HistorySlots - 1)];
                slot = new HistoryEntry(index, packet, now, 0);
                _packetsSent++;
                _bytesSent += packet.Length;

                var due = start + (i * spacing);
                if (due <= now && Volatile.Read(ref _queued) == 0)
                {
                    _socket.Send(packet, _remote);
                }
                else
                {
                    Interlocked.Increment(ref _queued);
                    _socket.Scheduler.Schedule(due, () =>
                    {
                        try { _socket.Send(packet, _remote); }
                        finally { Interlocked.Decrement(ref _queued); }
                    });
                }
            }
            _pacerNext = start + (count * spacing);
            _framesSent++;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
        }
        _socket.Scheduler.RemoveTicker(_ticker);
        _socket.Unregister(_key.Ssrc, this);
        lock (_feedbackGate)
        {
            _feedbackAead.Dispose();
        }
        lock (_gate)
        {
            _sendAead.Dispose();
            Array.Clear(_history);
        }
    }

    void IMediaEndpoint.OnDatagram(ReadOnlySpan<byte> datagram, SocketAddress from, long timestamp)
    {
        if (!from.Equals(_remote))
        {
            Interlocked.Increment(ref _rejected);
            return;
        }
        var header = datagram[..MediaWire.ControlHeaderSize];
        if ((header[0] & 0x0F) != MediaWire.TypeFeedback || BinaryPrimitives.ReadInt32BigEndian(header[8..]) != _key.Generation)
        {
            Interlocked.Increment(ref _rejected);
            return;
        }
        var kind = header[1];
        var fullIndex = BinaryPrimitives.ReadUInt64BigEndian(header[12..]);
        if ((fullIndex & MediaWire.FeedbackDomain) == 0)
        {
            Interlocked.Increment(ref _rejected);
            return;
        }
        var index = (long)(fullIndex & ~MediaWire.FeedbackDomain);
        var bodyLength = datagram.Length - MediaWire.ControlHeaderSize - MediaWire.TagSize;
        Span<byte> body = stackalloc byte[MediaWire.MaxDatagram];
        body = body[..bodyLength];
        Span<byte> nonce = stackalloc byte[12];
        lock (_feedbackGate)
        {
            if (_disposed || _feedbackReplay.IsReplayOrTooOld(index))
            {
                Interlocked.Increment(ref _rejected);
                return;
            }
            MediaWire.Nonce(_key.Salt12, _key.Ssrc, fullIndex, nonce);
            try
            {
                _feedbackAead.Decrypt(nonce, datagram.Slice(MediaWire.ControlHeaderSize, bodyLength), datagram[^MediaWire.TagSize..], body, header);
            }
            catch (CryptographicException)
            {
                Interlocked.Increment(ref _rejected);
                return;
            }
            _feedbackReplay.Accept(index);
        }

        switch (kind)
        {
            case MediaWire.FeedbackNack:
                HandleNack(body, timestamp);
                break;
            case MediaWire.FeedbackPli:
                Interlocked.Increment(ref _plis);
                KeyframeRequested?.Invoke();
                break;
            case MediaWire.FeedbackReport when body.Length >= 64:
                HandleReport(body, timestamp);
                break;
            default:
                Interlocked.Increment(ref _rejected);
                break;
        }
    }

    /// <summary>A fresh intra frame will replace the old chain. Keep packet counters monotonic.</summary>
    public void RetirePreviousFrames()
    {
        lock (_gate) _retransmitFloor = _nextIndex;
    }

    private void HandleNack(ReadOnlySpan<byte> body, long now)
    {
        Interlocked.Increment(ref _nacks);
        if (body.Length < 2)
        {
            return;
        }
        var count = Math.Min(BinaryPrimitives.ReadUInt16BigEndian(body), (body.Length - 2) / 8);
        var minGap = MediaSocket.ToTicks(TimeSpan.FromMilliseconds(5));
        for (var i = 0; i < count; i++)
        {
            var index = BinaryPrimitives.ReadInt64BigEndian(body[(2 + (i * 8))..]);
            byte[]? packet = null;
            lock (_gate)
            {
                if (_disposed || index < 0)
                {
                    return;
                }
                if (index < _retransmitFloor) continue;
                ref var slot = ref _history[index & (HistorySlots - 1)];
                if (slot.Packet is not null && slot.Index == index && now - slot.SentAt <= _historyTicks)
                {
                    if (now - slot.LastRetransmit >= minGap)
                    {
                        slot = slot with { LastRetransmit = now };
                        packet = slot.Packet;
                    }
                }
                else
                {
                    _missingHistory++;
                }
            }
            if (packet is not null)
            {
                Interlocked.Increment(ref _retransmitted);
                _socket.Send(packet, _remote);
            }
        }
    }

    private void HandleReport(ReadOnlySpan<byte> body, long now)
    {
        Interlocked.Increment(ref _reports);
        var highest = BinaryPrimitives.ReadInt64BigEndian(body);
        var cumulativeLost = BinaryPrimitives.ReadInt64BigEndian(body[8..]);
        var fractionPpm = BinaryPrimitives.ReadUInt32BigEndian(body[16..]);
        var jitter100ns = BinaryPrimitives.ReadUInt32BigEndian(body[20..]);
        var bitrate = BinaryPrimitives.ReadInt64BigEndian(body[24..]);
        var lastSr = BinaryPrimitives.ReadInt64BigEndian(body[32..]);
        var delaySinceSr = BinaryPrimitives.ReadInt64BigEndian(body[40..]);
        var delivered = BinaryPrimitives.ReadInt64BigEndian(body[48..]);
        var dropped = BinaryPrimitives.ReadInt64BigEndian(body[56..]);
        TimeSpan? rtt = null;
        if (lastSr > 0)
        {
            var rttTicks = now - lastSr - (long)(delaySinceSr / 1e7 * Stopwatch.Frequency);
            if (rttTicks >= 0 && rttTicks < Stopwatch.Frequency * 10)
            {
                var previous = Interlocked.Read(ref _rttTicks);
                var smoothed = previous < 0 ? rttTicks : ((previous * 7) + rttTicks) / 8;
                Interlocked.Exchange(ref _rttTicks, smoothed);
                rtt = TimeSpan.FromSeconds((double)rttTicks / Stopwatch.Frequency);
            }
        }
        ReportReceived?.Invoke(new ReceiverReport(
            Math.Clamp(fractionPpm / 1_000_000.0, 0, 1), cumulativeLost, TimeSpan.FromTicks(jitter100ns), bitrate, rtt, highest, delivered, dropped));
    }

    private void OnTick(long now)
    {
        if (now < _nextReportDue)
        {
            return;
        }
        _nextReportDue = now + MediaSocket.ToTicks(_options.SenderReportInterval);
        byte[] packet;
        lock (_gate)
        {
            if (_disposed || _packetsSent == 0)
            {
                return;
            }
            var index = (ulong)(MediaWire.SenderControlDomain | _nextControlIndex++);
            packet = new byte[MediaWire.ControlHeaderSize + 32 + MediaWire.TagSize];
            var header = packet.AsSpan(0, MediaWire.ControlHeaderSize);
            MediaWire.WriteControlHeader(header, MediaWire.TypeSenderReport, 0, _key.Ssrc, _key.Generation, index);
            Span<byte> body = stackalloc byte[32];
            // Sender timestamp in Stopwatch ticks (opaque to the receiver, echoed back in reports).
            BinaryPrimitives.WriteInt64BigEndian(body, Stopwatch.GetTimestamp());
            BinaryPrimitives.WriteInt64BigEndian(body[8..], _packetsSent);
            BinaryPrimitives.WriteInt64BigEndian(body[16..], _bytesSent);
            var rtt = Interlocked.Read(ref _rttTicks);
            BinaryPrimitives.WriteInt64BigEndian(body[24..], rtt < 0 ? -1 : (long)(rtt * 1e7 / Stopwatch.Frequency));
            Span<byte> nonce = stackalloc byte[12];
            MediaWire.Nonce(_key.Salt12, _key.Ssrc, index, nonce);
            _sendAead.Encrypt(nonce, body, packet.AsSpan(MediaWire.ControlHeaderSize, 32), packet.AsSpan(MediaWire.ControlHeaderSize + 32), header);
        }
        _socket.Send(packet, _remote);
    }

    private readonly record struct HistoryEntry(long Index, byte[]? Packet, long SentAt, long LastRetransmit);
}
