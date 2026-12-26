using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace LanCamera.Transport;

public sealed class MediaReceiverOptions
{
    /// <summary>How long the head-of-line frame may stay incomplete before it is dropped (then a keyframe is awaited).</summary>
    public TimeSpan FrameDeadline { get; init; } = TimeSpan.FromMilliseconds(150);

    /// <summary>Reorder tolerance before a missing packet is NACKed.</summary>
    public TimeSpan NackDelay { get; init; } = TimeSpan.FromMilliseconds(5);

    public int MaxNackRetries { get; init; } = 3;

    /// <summary>Send PLI automatically after a loss that breaks the decode chain, and repeat while waiting.</summary>
    public bool AutoKeyframeRequest { get; init; } = true;

    /// <summary>Interval of repeated automatic PLIs while waiting for a keyframe.</summary>
    public TimeSpan KeyframeRequestRepeat { get; init; } = TimeSpan.FromMilliseconds(250);

    public TimeSpan ReportInterval { get; init; } = TimeSpan.FromMilliseconds(250);
    /// <summary>Non-blocking wake-up only. Runs inside the receiver lock.</summary>
    public Action? SlowTrainSignal { get; init; }

    /// <summary>Upper bound for one access unit.</summary>
    public int MaxFrameBytes { get; init; } = 16 * 1024 * 1024;

    /// <summary>Upper bound for all partially received frames.</summary>
    public int MaxBufferedBytes { get; init; } = 64 * 1024 * 1024;

    /// <summary>Gaps larger than this (packets) or after a silence longer than FrameDeadline are not NACKed.</summary>
    public int MaxNackGap { get; init; } = 1024;
}

/// <summary>A reassembled access unit. <see cref="ArrivalTicks"/> is the <see cref="Stopwatch"/> timestamp of completion.</summary>
public sealed record ReceivedFrame(byte[] Data, long Capture100ns, long Sequence, bool Keyframe, long ArrivalTicks)
{
    /// <summary>When the other side handed the frame to the network, on its clock; the capture time when it does not say.</summary>
    public long Sent100ns { get; init; } = Capture100ns;
}

public readonly record struct MediaReceiverStats(
    long PacketsReceived,
    long BytesReceived,
    long PacketsLost,
    long PacketsRecovered,
    long PacketsUnrecovered,
    long FramesDelivered,
    long FramesDropped,
    long FramesDiscarded,
    long NacksSent,
    long NackedPackets,
    long KeyframeRequestsSent,
    long DecryptFailures,
    long ReplayRejected,
    long WrongGeneration,
    long UnexpectedSource,
    long Malformed);

/// <summary>
/// Receives one encrypted media stream: authenticates and de-duplicates packets, reassembles frames, NACKs gaps,
/// delivers complete frames in order with no added buffering, and after an unrecoverable loss withholds
/// frames until the next keyframe (requesting one via PLI).
/// </summary>
public sealed class MediaReceiver : IDisposable, IMediaEndpoint
{
    private const int MaxNacksPerPacket = 150;
    private long _recentPacketRate;
    private long _congestedUntil;
    private const int MaxFramesInFlight = 256;
    private readonly MediaSocket _socket;
    private readonly SocketAddress _remote;
    private readonly MediaKey _key;
    private readonly MediaReceiverOptions _options;
    private readonly AesGcm _aead;
    private readonly object _gate = new();
    private readonly object _deliverGate = new();
    private readonly ReplayWindow _replay = new();
    private readonly ReplayWindow _controlReplay = new();
    private readonly Dictionary<long, MissingPacket> _missing = [];
    private readonly Dictionary<long, FrameAssembly> _frames = [];
    private readonly Queue<ReceivedFrame> _deliveries = new();
    private readonly Action<long> _ticker;
    private readonly long _deadlineTicks, _nackDelayTicks, _reportTicks, _pliRepeatTicks, _pliMinTicks;
    private readonly byte[] _scratch = new byte[MediaWire.MaxDatagram];
    private long _highest = -1;
    private long _highestFrame = -1;
    private long _nextFrame = -1;
    private bool _waitingForKeyframe = true;
    private long _lastPacketAt;
    private long _lastPliAt = long.MinValue / 2;
    private long _nextFeedbackIndex;
    private long _nextReportAt;
    private long _bufferedBytes;
    // Reporting state
    private long _reportBaseHighest = -1;
    private long _intervalLost;
    private long _intervalBytes;
    private long _intervalStart;
    private long _lastSrSenderTime;
    private long _lastSrArrival;
    private long _senderRttTicks = -1;
    private double _jitterTicks;
    private long _prevTransit = long.MinValue;
    // Stats
    private long _packets, _bytes, _lost, _recovered, _unrecovered, _delivered, _dropped, _discarded, _nacksSent, _nackedPackets, _plisSent,
        _decryptFailures, _replays, _wrongGeneration, _unexpectedSource, _malformed;
    private bool _disposed;

    public MediaReceiver(MediaSocket socket, IPEndPoint expectedRemote, MediaKey key, MediaReceiverOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(socket);
        ArgumentNullException.ThrowIfNull(expectedRemote);
        ArgumentNullException.ThrowIfNull(key);
        key.Validate();
        _options = options ?? new MediaReceiverOptions();
        _socket = socket;
        _remote = socket.ToSocketAddress(expectedRemote);
        _key = key;
        _aead = new AesGcm(key.Key16, MediaWire.TagSize);
        _deadlineTicks = MediaSocket.ToTicks(_options.FrameDeadline);
        _nackDelayTicks = MediaSocket.ToTicks(_options.NackDelay);
        _reportTicks = MediaSocket.ToTicks(_options.ReportInterval);
        _pliRepeatTicks = MediaSocket.ToTicks(_options.KeyframeRequestRepeat);
        _pliMinTicks = MediaSocket.ToTicks(TimeSpan.FromMilliseconds(100));
        _intervalStart = Stopwatch.GetTimestamp();
        socket.RegisterReceiver(key.Ssrc, this);
        _ticker = OnTick;
        socket.Scheduler.AddTicker(_ticker);
    }

    /// <summary>
    /// Raised for each frame, strictly in send order, never for frames that cannot be decoded (after a loss, only from
    /// the next keyframe on). Runs on the socket's receive or timer thread; hand the frame off quickly.
    /// </summary>
    public event Action<ReceivedFrame>? FrameReceived;
    private int _slowTrain;
    private long _nextTrain;
    public bool ConsumeSlowTrain() => Interlocked.Exchange(ref _slowTrain, 0) != 0;

    // Normal pacing is 5 ms. Ignore isolated stalls, keyframes and reordered packets.
    internal static bool SlowTrain(int intervals, double spanMs, double largestGapMs)
        => intervals >= 5 && ((spanMs >= 32 && largestGapMs <= 20 && largestGapMs <= spanMs * 0.45) ||
            // Small 720p frames can finish in less than 32 ms even as the
            // bottleneck fills. Require distributed delays on this shorter path.
            (spanMs >= 16 && largestGapMs <= spanMs * 0.30 && largestGapMs <= 8));

    public uint Ssrc => _key.Ssrc;

    public int Generation => _key.Generation;

    public bool IsWaitingForKeyframe
    {
        get
        {
            lock (_gate)
            {
                return _waitingForKeyframe;
            }
        }
    }

    public MediaReceiverStats Stats
    {
        get
        {
            lock (_gate)
            {
                return new(_packets, _bytes, _lost, _recovered, _unrecovered, _delivered, _dropped, _discarded, _nacksSent, _nackedPackets, _plisSent,
                    _decryptFailures, _replays, _wrongGeneration, _unexpectedSource, _malformed);
            }
        }
    }

    /// <summary>Asks the sender for a keyframe (PLI). Rate-limited to one per 100 ms.</summary>
    public void RequestKeyframe()
    {
        lock (_gate)
        {
            SendPliLocked(Stopwatch.GetTimestamp());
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
            _frames.Clear();
            _missing.Clear();
        }
        _socket.Scheduler.RemoveTicker(_ticker);
        _socket.Unregister(_key.Ssrc, this);
        lock (_gate)
        {
            _aead.Dispose();
        }
    }

    void IMediaEndpoint.OnDatagram(ReadOnlySpan<byte> datagram, SocketAddress from, long timestamp)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }
            if (!from.Equals(_remote))
            {
                _unexpectedSource++;
                return;
            }
            var type = datagram[0] & 0x0F;
            if (type == MediaWire.TypeSenderReport)
            {
                HandleSenderReportLocked(datagram, timestamp);
            }
            else if (type == MediaWire.TypeMedia)
            {
                HandleMediaLocked(datagram, timestamp);
            }
            else
            {
                _malformed++;
            }
        }
        Drain();
    }

    private void HandleSenderReportLocked(ReadOnlySpan<byte> datagram, long now)
    {
        if (datagram.Length != MediaWire.ControlHeaderSize + 32 + MediaWire.TagSize)
        {
            _malformed++;
            return;
        }
        var header = datagram[..MediaWire.ControlHeaderSize];
        if (BinaryPrimitives.ReadInt32BigEndian(header[8..]) != _key.Generation)
        {
            _wrongGeneration++;
            return;
        }
        var fullIndex = BinaryPrimitives.ReadUInt64BigEndian(header[12..]);
        if ((fullIndex & ~(ulong)MediaWire.SenderControlDomain) >> 62 != 0 || (fullIndex & (ulong)MediaWire.SenderControlDomain) == 0)
        {
            _malformed++;
            return;
        }
        var index = (long)(fullIndex & ~(ulong)MediaWire.SenderControlDomain);
        if (_controlReplay.IsReplayOrTooOld(index))
        {
            _replays++;
            return;
        }
        Span<byte> nonce = stackalloc byte[12];
        Span<byte> body = stackalloc byte[32];
        MediaWire.Nonce(_key.Salt12, _key.Ssrc, fullIndex, nonce);
        try
        {
            _aead.Decrypt(nonce, datagram.Slice(MediaWire.ControlHeaderSize, 32), datagram[^MediaWire.TagSize..], body, header);
        }
        catch (CryptographicException)
        {
            _decryptFailures++;
            return;
        }
        _controlReplay.Accept(index);
        _lastSrSenderTime = BinaryPrimitives.ReadInt64BigEndian(body);
        _lastSrArrival = now;
        var rtt100ns = BinaryPrimitives.ReadInt64BigEndian(body[24..]);
        _senderRttTicks = rtt100ns < 0 ? -1 : (long)(rtt100ns / 1e7 * Stopwatch.Frequency);
    }

    private void HandleMediaLocked(ReadOnlySpan<byte> datagram, long now)
    {
        if (datagram.Length < MediaWire.MediaHeaderSize + MediaWire.TagSize)
        {
            _malformed++;
            return;
        }
        var header = datagram[..MediaWire.MediaHeaderSize];
        if (BinaryPrimitives.ReadInt32BigEndian(header[8..]) != _key.Generation)
        {
            _wrongGeneration++;
            return;
        }
        var index = MediaWire.Extend32(_highest, BinaryPrimitives.ReadUInt32BigEndian(header[12..]));
        if (index < 0 || index >= MediaWire.SenderControlDomain || _replay.IsReplayOrTooOld(index))
        {
            _replays++;
            return;
        }
        var payloadLength = datagram.Length - MediaWire.MediaHeaderSize - MediaWire.TagSize;
        Span<byte> nonce = stackalloc byte[12];
        MediaWire.Nonce(_key.Salt12, _key.Ssrc, (ulong)index, nonce);
        var payload = _scratch.AsSpan(0, payloadLength);
        try
        {
            _aead.Decrypt(nonce, datagram.Slice(MediaWire.MediaHeaderSize, payloadLength), datagram[^MediaWire.TagSize..], payload, header);
        }
        catch (CryptographicException)
        {
            _decryptFailures++;
            return;
        }
        _replay.Accept(index);
        _packets++;
        _bytes += datagram.Length;
        _intervalBytes += datagram.Length;

        // Loss detection.
        var silence = _lastPacketAt != 0 && now - _lastPacketAt > _deadlineTicks;
        _lastPacketAt = now;
        if (_highest < 0)
        {
            _highest = index;
            _reportBaseHighest = index - 1;
        }
        else if (index > _highest)
        {
            var gap = index - _highest - 1;
            if (gap > 0)
            {
                _lost += gap;
                _intervalLost += gap;
                if (gap <= _options.MaxNackGap && !silence)
                {
                    for (var i = _highest + 1; i < index; i++)
                    {
                        _missing[i] = new MissingPacket(now, 0, 0);
                    }
                }
                else
                {
                    // Too much is gone to repair in time: resynchronise on the next keyframe.
                    _unrecovered += gap;
                    EnterWaitForKeyframeLocked(now);
                }
            }
            _highest = index;
        }
        else if (_missing.Remove(index, out var missing))
        {
            if (missing.NackCount > 0)
            {
                _recovered++;
            }
        }

        // Frame assembly.
        var flags = header[1];
        var keyframe = (flags & MediaWire.FlagKeyframe) != 0;
        var frameId = MediaWire.Extend32(_highestFrame, BinaryPrimitives.ReadUInt32BigEndian(header[16..]));
        var fragIndex = BinaryPrimitives.ReadUInt16BigEndian(header[20..]);
        var fragCount = BinaryPrimitives.ReadUInt16BigEndian(header[22..]);
        var frameLength = BinaryPrimitives.ReadUInt32BigEndian(header[24..]);
        var fragOffset = BinaryPrimitives.ReadUInt32BigEndian(header[28..]);
        if (frameId < 0 || fragCount == 0 || fragIndex >= fragCount || frameLength > (uint)_options.MaxFrameBytes
            || (ulong)fragOffset + (ulong)payloadLength > frameLength)
        {
            _malformed++;
            return;
        }
        if (frameId > _highestFrame)
        {
            _highestFrame = frameId;
        }
        if (_nextFrame >= 0 && frameId < _nextFrame)
        {
            return; // Belongs to a frame that was already delivered or given up.
        }
        if (_nextFrame < 0)
        {
            _nextFrame = frameId;
        }

        if (!_frames.TryGetValue(frameId, out var frame))
        {
            if (_frames.Count >= MaxFramesInFlight || _bufferedBytes + frameLength > _options.MaxBufferedBytes)
            {
                DropAllLocked(now);
                EnterWaitForKeyframeLocked(now);
                _nextFrame = frameId;
            }
            frame = new FrameAssembly(frameId, fragCount, (int)frameLength, keyframe,
                BinaryPrimitives.ReadInt64BigEndian(header[32..]), BinaryPrimitives.ReadInt64BigEndian(header[40..]), index - fragIndex, now)
                { SentAge = BinaryPrimitives.ReadUInt16BigEndian(header[2..]) };
            _frames.Add(frameId, frame);
            _bufferedBytes += frameLength;
            if (_waitingForKeyframe && !keyframe && _options.AutoKeyframeRequest && !HasPendingKeyframeLocked(now))
            {
                SendPliLocked(now); // joined mid-stream or lost the decode chain: ask right away
            }
        }
        else if (frame.FragmentCount != fragCount || frame.Data.Length != frameLength || frame.Keyframe != keyframe || frame.FirstIndex != index - fragIndex)
        {
            _malformed++;
            return;
        }
        if (fragIndex != frame.ReceivedCount || index != _highest) frame.TrainDone = true;
        if (!frame.Keyframe && !frame.TrainDone && now >= _nextTrain && _options.SlowTrainSignal is not null)
        {
            var gap = now - frame.LastArrival;
            if (gap >= Stopwatch.Frequency / 1000) frame.Spaced++;
            frame.MaxGap = Math.Max(frame.MaxGap, gap);
            if (SlowTrain(frame.Spaced, (now - frame.FirstArrival) * 1000d / Stopwatch.Frequency,
                frame.MaxGap * 1000d / Stopwatch.Frequency))
            {
                frame.TrainDone = true;
                _nextTrain = now + Stopwatch.Frequency;
                if (Interlocked.Exchange(ref _slowTrain, 1) == 0) _options.SlowTrainSignal();
            }
        }
        frame.LastArrival = now;
        if (!frame.Discarded && !frame.Received[fragIndex])
        {
            frame.Received[fragIndex] = true;
            frame.ReceivedCount++;
            payload.CopyTo(frame.Data.AsSpan((int)fragOffset));
        }
        if (fragIndex == 0)
        {
            UpdateJitterLocked(now, frame.Capture100ns);
        }
        if (frame.IsComplete)
        {
            frame.CompletedAt = now;
        }
        TryDeliverLocked(now);
    }

    /// <summary>A keyframe is still being received (and can still be repaired), so another PLI would only add load.</summary>
    private bool HasPendingKeyframeLocked(long now)
    {
        foreach (var f in _frames.Values)
        {
            if (f.Keyframe && !f.Discarded && now - f.FirstArrival <= _deadlineTicks)
            {
                return true;
            }
        }
        return false;
    }

    private void UpdateJitterLocked(long now, long capture100ns)
    {
        var transit = now - (long)(capture100ns / 1e7 * Stopwatch.Frequency);
        if (_prevTransit != long.MinValue)
        {
            var d = Math.Abs(transit - _prevTransit);
            _jitterTicks += (d - _jitterTicks) / 16.0;
        }
        _prevTransit = transit;
    }

    private void TryDeliverLocked(long now)
    {
        while (_nextFrame >= 0)
        {
            if (_waitingForKeyframe)
            {
                // Complete non-key frames cannot be decoded: discard them (keep a marker so late packets are ignored).
                FrameAssembly? key = null;
                foreach (var f in _frames.Values)
                {
                    if (f.IsComplete && !f.Discarded)
                    {
                        if (f.Keyframe)
                        {
                            if (key is null || f.Id < key.Id)
                            {
                                key = f;
                            }
                        }
                    }
                }
                foreach (var f in _frames.Values)
                {
                    if (f.IsComplete && !f.Keyframe && !f.Discarded && (key is null || f.Id < key.Id))
                    {
                        DiscardLocked(f);
                    }
                }
                if (key is null)
                {
                    return;
                }
                SkipToLocked(key.Id);
                _waitingForKeyframe = false;
            }

            if (_frames.TryGetValue(_nextFrame, out var head) && head.IsComplete && !head.Discarded)
            {
                DeliverLocked(head, now);
                continue;
            }

            // Head of line is incomplete: a later complete keyframe makes waiting pointless.
            FrameAssembly? laterKey = null;
            foreach (var f in _frames.Values)
            {
                if (f.Id > _nextFrame && f.Keyframe && f.IsComplete && !f.Discarded && (laterKey is null || f.Id < laterKey.Id))
                {
                    laterKey = f;
                }
            }
            if (laterKey is null)
            {
                return;
            }
            SkipToLocked(laterKey.Id);
        }
    }

    private void DeliverLocked(FrameAssembly frame, long now)
    {
        _frames.Remove(frame.Id);
        _bufferedBytes -= frame.Data.Length;
        _nextFrame = frame.Id + 1;
        _delivered++;
        _deliveries.Enqueue(new ReceivedFrame(frame.Data, frame.Capture100ns, frame.Sequence, frame.Keyframe, frame.CompletedAt != 0 ? frame.CompletedAt : now)
            { Sent100ns = frame.Capture100ns + Math.Max(0, frame.SentAge - 1) * 10_000L });
        ForgetMissingBeforeLocked(frame.FirstIndex + frame.FragmentCount);
    }

    /// <summary>Drops every frame below <paramref name="frameId"/> and makes it the next frame to deliver.</summary>
    private void SkipToLocked(long frameId)
    {
        var dropped = new List<long>();
        foreach (var f in _frames.Values)
        {
            if (f.Id < frameId)
            {
                dropped.Add(f.Id);
            }
        }
        // Frames that never produced a single packet are counted from the id gap.
        var known = 0L;
        foreach (var id in dropped)
        {
            var f = _frames[id];
            if (!f.Discarded)
            {
                if (f.IsComplete)
                {
                    _discarded++;
                }
                else
                {
                    _dropped++;
                }
            }
            known++;
            _bufferedBytes -= f.Data.Length;
            _frames.Remove(id);
        }
        if (_nextFrame >= 0 && frameId > _nextFrame)
        {
            _dropped += Math.Max(0, frameId - _nextFrame - known);
        }
        _nextFrame = frameId;
        if (_frames.TryGetValue(frameId, out var target))
        {
            ForgetMissingBeforeLocked(target.FirstIndex);
        }
    }

    private void DiscardLocked(FrameAssembly frame)
    {
        frame.Discarded = true;
        _discarded++;
        _bufferedBytes -= frame.Data.Length;
        frame.Data = [];
    }

    private void DropAllLocked(long now)
    {
        foreach (var f in _frames.Values)
        {
            if (!f.Discarded)
            {
                _dropped++;
            }
        }
        _frames.Clear();
        _bufferedBytes = 0;
        _unrecovered += _missing.Count;
        _missing.Clear();
        _ = now;
    }

    private void ForgetMissingBeforeLocked(long index)
    {
        if (_missing.Count == 0)
        {
            return;
        }
        List<long>? stale = null;
        foreach (var key in _missing.Keys)
        {
            if (key < index)
            {
                (stale ??= []).Add(key);
            }
        }
        if (stale is not null)
        {
            foreach (var key in stale)
            {
                _missing.Remove(key);
                _unrecovered++;
            }
        }
    }

    private void EnterWaitForKeyframeLocked(long now)
    {
        if (!_waitingForKeyframe)
        {
            _waitingForKeyframe = true;
        }
        if (_options.AutoKeyframeRequest)
        {
            SendPliLocked(now);
        }
    }

    private void OnTick(long now)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }
            CheckDeadlineLocked(now);
            DetectTailLossLocked(now);
            // Send one early report only if a large gap persists past the
            // reorder window. Reset the regular timer to avoid duplicate cuts.
            if (now >= _nextReportAt || (_missing.Count >= 24 &&
                now - _intervalStart >= Stopwatch.Frequency / 10 &&
                _intervalLost >= (_highest - _reportBaseHighest) * 0.60 &&
                _missing.Values.Where(m => now - m.DetectedAt >= _nackDelayTicks).Take(24).Count() == 24))
            {
                _nextReportAt = now + _reportTicks;
                if (_packets > 0) SendReportLocked(now);
            }
            SendNacksLocked(now);
            PurgeLocked(now);
            if (_waitingForKeyframe && _options.AutoKeyframeRequest && _packets > 0 && now - _lastPliAt >= _pliRepeatTicks && !HasPendingKeyframeLocked(now))
            {
                SendPliLocked(now);
            }
        }
        Drain();
    }

    private void CheckDeadlineLocked(long now)
    {
        if (_waitingForKeyframe || _nextFrame < 0)
        {
            return;
        }
        // The head of line has been holding up delivery since the earliest packet of any pending frame.
        var since = long.MaxValue;
        foreach (var f in _frames.Values)
        {
            if (f.Id >= _nextFrame && f.FirstArrival < since)
            {
                since = f.FirstArrival;
            }
        }
        if (since == long.MaxValue || now - since <= _deadlineTicks)
        {
            return;
        }
        if (_frames.TryGetValue(_nextFrame, out var head) && head.IsComplete)
        {
            return;
        }
        // Give up on the head frame: everything after it depends on it.
        if (head is not null)
        {
            _frames.Remove(head.Id);
            _bufferedBytes -= head.Data.Length;
            ForgetMissingBeforeLocked(head.FirstIndex + head.FragmentCount);
        }
        _dropped++;
        _nextFrame++;
        EnterWaitForKeyframeLocked(now);
        TryDeliverLocked(now);
    }

    private void DetectTailLossLocked(long now)
    {
        // Packets after the highest received index are invisible to gap detection; frames tell us how many to expect.
        var threshold = _nackDelayTicks + MediaSocket.ToTicks(TimeSpan.FromMilliseconds(10));
        foreach (var f in _frames.Values)
        {
            if (f.Discarded || f.IsComplete || now - f.LastArrival < threshold)
            {
                continue;
            }
            var last = f.FirstIndex + f.FragmentCount - 1;
            if (last <= _highest)
            {
                continue;
            }
            for (var i = _highest + 1; i <= last; i++)
            {
                _missing.TryAdd(i, new MissingPacket(now - _nackDelayTicks, 0, 0));
                _lost++;
                _intervalLost++;
            }
            _highest = last;
        }
    }

    // Leave at least half the deadline for the feedback trip and fresh video.
    // Never penalise small, repairable gaps or ordinary Wi-Fi reordering.
    internal static bool RepairWouldOverrun(int due, long packetsPerSecond, TimeSpan deadline)
        => due >= 24 && packetsPerSecond > 0 && due > packetsPerSecond * deadline.TotalSeconds / 2;

    private void SendNacksLocked(long now)
    {
        if (_missing.Count == 0)
        {
            return;
        }
        var rtt = _senderRttTicks > 0 ? _senderRttTicks : MediaSocket.ToTicks(TimeSpan.FromMilliseconds(10));
        var retryTicks = Math.Clamp(rtt + (rtt / 2), MediaSocket.ToTicks(TimeSpan.FromMilliseconds(8)), MediaSocket.ToTicks(TimeSpan.FromMilliseconds(60)));
        List<long>? due = null;
        List<long>? expired = null;
        foreach (var (index, entry) in _missing)
        {
            if (now - entry.DetectedAt > _deadlineTicks)
            {
                (expired ??= []).Add(index);
                continue;
            }
            if (now - entry.DetectedAt < _nackDelayTicks || entry.NackCount >= _options.MaxNackRetries
                || (entry.NackCount > 0 && now - entry.LastNackAt < retryTicks))
            {
                continue;
            }
            (due ??= []).Add(index);
        }
        if (expired is not null)
        {
            foreach (var index in expired)
            {
                _missing.Remove(index);
                _unrecovered++;
            }
        }
        if (due is null)
        {
            return;
        }
        if (_options.AutoKeyframeRequest && now < _congestedUntil &&
            RepairWouldOverrun(due.Count, _recentPacketRate, _options.FrameDeadline))
        {
            // During a burst, retrying hundreds of fragments fills the same
            // bottleneck. Preserve a newer IDR if it only needs a few fragments.
            long newest = -1;
            foreach (var f in _frames.Values)
                if (f.Keyframe && !f.Discarded && now - f.FirstArrival <= _deadlineTicks)
                    newest = Math.Max(newest, f.FirstIndex);
            if (newest >= 0 && !RepairWouldOverrun(due.Count(i => i >= newest), _recentPacketRate, _options.FrameDeadline))
            {
                ForgetMissingBeforeLocked(newest);
                due.RemoveAll(i => i < newest);
            }
            else
            {
                ForgetMissingBeforeLocked(_highest + 1);
                EnterWaitForKeyframeLocked(now);
                return;
            }
        }
        due.Sort();
        for (var start = 0; start < due.Count; start += MaxNacksPerPacket)
        {
            var count = Math.Min(MaxNacksPerPacket, due.Count - start);
            var body = new byte[2 + (count * 8)];
            BinaryPrimitives.WriteUInt16BigEndian(body, (ushort)count);
            for (var i = 0; i < count; i++)
            {
                var index = due[start + i];
                BinaryPrimitives.WriteInt64BigEndian(body.AsSpan(2 + (i * 8)), index);
                var entry = _missing[index];
                _missing[index] = entry with { NackCount = entry.NackCount + 1, LastNackAt = now };
            }
            _nackedPackets += count;
            _nacksSent++;
            SendFeedbackLocked(MediaWire.FeedbackNack, body);
        }
    }

    private void PurgeLocked(long now)
    {
        if (_frames.Count == 0)
        {
            return;
        }
        List<long>? stale = null;
        foreach (var f in _frames.Values)
        {
            // While waiting for a keyframe, incomplete frames that can no longer be repaired are useless.
            if ((f.Discarded && now - f.LastArrival > _deadlineTicks)
                || (_waitingForKeyframe && !f.IsComplete && now - f.FirstArrival > 2 * _deadlineTicks))
            {
                (stale ??= []).Add(f.Id);
            }
        }
        if (stale is null)
        {
            return;
        }
        foreach (var id in stale)
        {
            var f = _frames[id];
            if (!f.Discarded)
            {
                _dropped++;
                _bufferedBytes -= f.Data.Length;
            }
            _frames.Remove(id);
            if (id >= _nextFrame)
            {
                _nextFrame = id + 1;
            }
        }
    }

    private void SendPliLocked(long now)
    {
        if (_disposed || now - _lastPliAt < _pliMinTicks)
        {
            return;
        }
        _lastPliAt = now;
        _plisSent++;
        var body = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(body, (uint)_plisSent);
        SendFeedbackLocked(MediaWire.FeedbackPli, body);
    }

    private void SendReportLocked(long now)
    {
        var expected = _highest - _reportBaseHighest;
        var fraction = expected > 0 ? Math.Clamp((double)_intervalLost / expected, 0, 1) : 0;
        var seconds = (double)(now - _intervalStart) / Stopwatch.Frequency;
        if (seconds > 0 && expected > 0)
        {
            _recentPacketRate = Math.Max(1L, (long)(Math.Max(0L, expected - _intervalLost) / seconds));
            if (fraction >= 0.30 && _intervalLost >= 24)
                _congestedUntil = now + 2 * _reportTicks;
        }
        var bitrate = seconds > 0 ? (long)(_intervalBytes * 8 / seconds) : 0;
        var body = new byte[64];
        var span = body.AsSpan();
        BinaryPrimitives.WriteInt64BigEndian(span, _highest);
        BinaryPrimitives.WriteInt64BigEndian(span[8..], _lost);
        BinaryPrimitives.WriteUInt32BigEndian(span[16..], (uint)(fraction * 1_000_000));
        BinaryPrimitives.WriteUInt32BigEndian(span[20..], (uint)Math.Min(uint.MaxValue, _jitterTicks * 1e7 / Stopwatch.Frequency));
        BinaryPrimitives.WriteInt64BigEndian(span[24..], bitrate);
        BinaryPrimitives.WriteInt64BigEndian(span[32..], _lastSrSenderTime);
        BinaryPrimitives.WriteInt64BigEndian(span[40..], _lastSrArrival == 0 ? 0 : (long)((now - _lastSrArrival) * 1e7 / Stopwatch.Frequency));
        BinaryPrimitives.WriteInt64BigEndian(span[48..], _delivered);
        BinaryPrimitives.WriteInt64BigEndian(span[56..], _dropped);
        SendFeedbackLocked(MediaWire.FeedbackReport, body);
        _reportBaseHighest = _highest;
        _intervalLost = 0;
        _intervalBytes = 0;
        _intervalStart = now;
    }

    private void SendFeedbackLocked(byte kind, ReadOnlySpan<byte> body)
    {
        var index = MediaWire.FeedbackDomain | (ulong)_nextFeedbackIndex++;
        var packet = new byte[MediaWire.ControlHeaderSize + body.Length + MediaWire.TagSize];
        var header = packet.AsSpan(0, MediaWire.ControlHeaderSize);
        MediaWire.WriteControlHeader(header, MediaWire.TypeFeedback, kind, _key.Ssrc, _key.Generation, index);
        Span<byte> nonce = stackalloc byte[12];
        MediaWire.Nonce(_key.Salt12, _key.Ssrc, index, nonce);
        _aead.Encrypt(nonce, body, packet.AsSpan(MediaWire.ControlHeaderSize, body.Length), packet.AsSpan(MediaWire.ControlHeaderSize + body.Length), header);
        _socket.Send(packet, _remote);
    }

    private void Drain()
    {
        lock (_deliverGate)
        {
            while (true)
            {
                ReceivedFrame frame;
                lock (_gate)
                {
                    if (!_deliveries.TryDequeue(out frame!))
                    {
                        return;
                    }
                }
                try
                {
                    FrameReceived?.Invoke(frame);
                }
                catch (Exception ex)
                {
                    Microsoft.Extensions.Logging.LoggerExtensions.LogError(_socket.Logger, ex, "FrameReceived handler failed");
                }
            }
        }
    }

    private readonly record struct MissingPacket(long DetectedAt, int NackCount, long LastNackAt);

    private sealed class FrameAssembly(long id, int fragmentCount, int length, bool keyframe, long capture100ns, long sequence, long firstIndex, long firstArrival)
    {
        public long Id { get; } = id;

        public int FragmentCount { get; } = fragmentCount;

        public bool Keyframe { get; } = keyframe;

        public long Capture100ns { get; } = capture100ns;

        public long Sequence { get; } = sequence;

        public long FirstIndex { get; } = firstIndex;

        public long FirstArrival { get; } = firstArrival;

        public int SentAge { get; init; }

        public long LastArrival { get; set; } = firstArrival;
        public long MaxGap;
        public int Spaced;
        public bool TrainDone;

        public long CompletedAt { get; set; }

        public byte[] Data { get; set; } = new byte[length];

        public bool[] Received { get; } = new bool[fragmentCount];

        public int ReceivedCount { get; set; }

        public bool Discarded { get; set; }

        public bool IsComplete => ReceivedCount == FragmentCount;
    }
}
