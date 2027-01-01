using System.Diagnostics;
using LanCamera.Core;
using LanCamera.Runtime.Native;

namespace LanCamera.Runtime.Media;

/// <summary>Receives encoded access units (one per subscriber; each subscriber encrypts separately).</summary>
public interface IPacketSink
{
    string SinkId { get; }
    void Send(EncodedPacket packet);
}

/// <summary>
/// Encodes one local source at one quality and fans the compressed result out to all subscribers with that
/// quality (design 4: 同一の映像・画質では圧縮結果を再利用し、配信先ごとに暗号化).
/// Runs on its own thread with a newest-frame-wins mailbox so a slow encoder drops frames instead of
/// accumulating latency. Before every encode the source is re-checked against the send policy and the frame's
/// provenance flags (security doc 2: 配信直前).
/// </summary>
public sealed class StreamPublisher : IDisposable
{
    private readonly LocalSource _source;
    private readonly Func<SendDecision> _policyCheck;
    private readonly object _gate = new();
    private readonly Dictionary<string, IPacketSink> _sinks = [];
    private readonly AutoResetEvent _wake = new(false);
    private readonly CancellationTokenSource _cts = new();
    private readonly Thread _thread;
    private readonly IDisposable _lease;
    private readonly RollingStats _encodeMs = new();
    private VideoFrame? _pending;
    private H264Encoder? _encoder;
    private FrameScaler? _scaler;
    private volatile bool _keyframeRequested = true;
    private int _bitrateKbps;
    private long _lastKeyframeRequest;
    private long _nextThumbnail;

    private readonly EncoderPool? _pool;
    private readonly bool _program;

    private readonly long _created = Stopwatch.GetTimestamp();
    private readonly bool _congestedStart;

    internal static int StartupCeiling(QualityProfile quality, bool congested, TimeSpan age)
        => congested && quality == QualityProfile.Thumb && age < TimeSpan.FromSeconds(20)
            ? 400 : quality.BitrateKbps;

    internal int BitrateCeiling => StartupCeiling(Quality, _congestedStart, Stopwatch.GetElapsedTime(_created));

    public StreamPublisher(LocalSource source, QualityProfile quality, Func<SendDecision> policyCheck, EncoderPool? pool = null,
        bool congestedStart = false, bool program = false)
    {
        _program = program;
        _pool = program ? null : pool; // pooled encoders refuse composited pictures, and must keep doing so
        _source = source;
        Quality = quality;
        _congestedStart = congestedStart;
        _bitrateKbps = BitrateCeiling;
        _policyCheck = policyCheck;
        _source.FrameArrived += OnFrame;
        _lease = source.Acquire();
        _thread = new Thread(Run) { IsBackground = true, Name = $"encode {source.Key} {quality.Name}",
            Priority = Environment.ProcessorCount <= 2 ? ThreadPriority.Normal : ThreadPriority.AboveNormal };
        _thread.Start();
    }

    public QualityProfile Quality { get; }
    public string SourceKey => _source.Key;
    public long FramesEncoded { get; private set; }
    public long FramesDropped { get; private set; }
    public long FramesRefused { get; private set; }
    public long PolicyStops { get; private set; }
    public CodecDescription? Codec => _encoder?.Description;
    public bool? ScalerGpu => _scaler?.IsGpu;
    public (double P50, double P95, double Max, int Count) EncodeTimes => _encodeMs.Summary();
    public string? LastError { get; private set; }

    public int SinkCount
    {
        get { lock (_gate) return _sinks.Count; }
    }

    public void AddSink(IPacketSink sink)
    {
        ArgumentNullException.ThrowIfNull(sink);
        lock (_gate) _sinks[sink.SinkId] = sink;
        RequestKeyframe(force: true); // new subscriber needs an IDR immediately
    }

    public bool RemoveSink(string sinkId)
    {
        lock (_gate) return _sinks.Remove(sinkId);
    }

    /// <summary>
    /// Asks for an IDR. Unless forced (new subscriber), requests are paced so that keyframes cannot take more than
    /// about a third of the current bitrate: under congestion each lost IDR would otherwise trigger the next one
    /// (a PLI storm that keeps the path saturated).
    /// </summary>
    public void RequestKeyframe(bool force = false)
    {
        var now = Stopwatch.GetTimestamp();
        if (!force && Stopwatch.GetElapsedTime(Interlocked.Read(ref _lastKeyframeRequest), now) < KeyframeInterval()) return;
        Interlocked.Exchange(ref _lastKeyframeRequest, now);
        _keyframeRequested = true;
    }

    public int BitrateKbps => Volatile.Read(ref _bitrateKbps);

    private long _lastKeyframeBytes;

    internal TimeSpan KeyframeInterval()
    {
        var seconds = Interlocked.Read(ref _lastKeyframeBytes) * 8.0 / (Math.Max(300, BitrateKbps) * 1000.0) * 3;
        return TimeSpan.FromSeconds(Math.Clamp(seconds, 0.1, 2.0));
    }

    public void SetBitrate(int kbps)
    {
        kbps = Math.Clamp(kbps, 300, Quality.BitrateKbps * 2);
        if (Interlocked.Exchange(ref _bitrateKbps, kbps) == kbps) return;
        // Applied by the encode thread, which owns the encoder: the caller (socket thread) never blocks on the
        // encoder and can never race its disposal.
        _bitrateDirty = true;
        _wake.Set();
    }

    private volatile bool _bitrateDirty;
    private int _appliedKbps;

    private void ApplyBitrate()
    {
        if (!_bitrateDirty || _encoder is null) return;
        _bitrateDirty = false;
        var kbps = Volatile.Read(ref _bitrateKbps);
        if (kbps == _appliedKbps) return;
        try
        {
            _encoder.SetBitrate(kbps);
            _appliedKbps = kbps;
        }
        catch (NativeMediaException ex) { LastError = ex.Message; }
    }

    private void OnFrame(LocalSource s, VideoFrame frame)
    {
        if (SinkCount == 0) return;
        // Decimate before copying or scaling. Use capture time so delayed callbacks
        // do not cause a burst of work on the thumbnail path.
        if (Quality.Fps < 30 && !_keyframeRequested)
        {
            var interval = 10_000_000L / Quality.Fps;
            var timestamp = frame.Capture100ns;
            var due = Interlocked.Read(ref _nextThumbnail);
            if (due - timestamp > interval / 8 && due - timestamp < 2 * interval) return;
            Interlocked.Exchange(ref _nextThumbnail,
                due > 0 && Math.Abs(timestamp - due) < interval / 2 ? due + interval : timestamp + interval);
        }
        var mine = frame.AddRef();
        VideoFrame? old;
        lock (_gate)
        {
            old = _pending;
            _pending = mine;
        }
        if (old is not null)
        {
            old.Dispose();
            FramesDropped++;
        }
        _wake.Set();
    }

    private void Run()
    {
        var ct = _cts.Token;
        // Create (or take a warm) encoder right away, in parallel with the source starting up.
        try { EnsureEncoder(Quality.Width, Quality.Height); }
        catch (NativeMediaException ex) { LastError = ex.Message; }
        while (!ct.IsCancellationRequested)
        {
            _wake.WaitOne(200);
            ApplyBitrate();
            VideoFrame? f;
            lock (_gate)
            {
                f = _pending;
                _pending = null;
            }
            if (f is null) continue;
            using (f)
            {
                try { EncodeOne(f); }
                catch (NativeMediaException ex)
                {
                    LastError = ex.Message;
                    RuntimeLog.Error($"encode {_source.Key}", ex);
                    _encoder?.Dispose();
                    _encoder = null;
                    _keyframeRequested = true;
                }
            }
        }
    }

    private void EncodeOne(VideoFrame frame)
    {
        // Last line of the loop prevention: policy and provenance checked immediately before sending.
        var decision = _policyCheck();
        if (!decision.Allowed)
        {
            PolicyStops++;
            LastError = "policy:" + decision.Reason;
            return;
        }
        // The one exception (v0.1.9): this node's own program, and then nothing else.
        if (_program ? !frame.IsComposited : _source.Descriptor.Origin == InputOrigin.ScreenCapture
            ? !frame.IsScreenFrame : !frame.IsSendableOrigin)
        {
            FramesRefused++;
            LastError = "derived-frame-refused";
            RuntimeLog.Warn($"refused derived frame on {_source.Key}");
            return;
        }
        var sw = Stopwatch.StartNew();
        var w = Quality.Width;
        var h = Quality.Height;
        VideoFrame toEncode = frame;
        VideoFrame? scaled = null;
        if (frame.Width != w || frame.Height != h)
        {
            _scaler ??= new FrameScaler();
            scaled = _scaler.Scale(frame, w, h);
            toEncode = scaled;
        }
        try
        {
            EnsureEncoder(w, h);
            var key = _keyframeRequested;
            _keyframeRequested = false;
            if (!_encoder.Encode(toEncode, key))
            {
                FramesRefused++;
                return;
            }
            FramesEncoded++;
        }
        finally
        {
            scaled?.Dispose();
        }
        _encodeMs.Add(sw.Elapsed.TotalMilliseconds);
    }

    [System.Diagnostics.CodeAnalysis.MemberNotNull(nameof(_encoder))]
    private void EnsureEncoder(int w, int h)
    {
        if (_encoder is not null && _encoder.Width == w && _encoder.Height == h) return;
        _encoder?.Dispose();
        var sw = Stopwatch.StartNew();
        var kbps = Volatile.Read(ref _bitrateKbps);
        _encoder = _pool?.Take(w, h, Quality.Fps, kbps) ?? new H264Encoder(w, h, Quality.Fps, kbps, Quality.Fps * 2, program: _program);
        _encoder.PacketReady += Distribute;
        _appliedKbps = kbps;
        _keyframeRequested = true;
        RuntimeLog.Info($"encoder {_source.Key} {Quality.Name}: {_encoder.Description.Name} hw={_encoder.Description.IsHardware} ready in {sw.Elapsed.TotalMilliseconds:0} ms");
    }

    private void Distribute(EncodedPacket packet)
    {
        if (packet.Keyframe) Interlocked.Exchange(ref _lastKeyframeBytes, packet.Data.Length);
        IPacketSink[] sinks;
        lock (_gate) sinks = [.. _sinks.Values];
        foreach (var s in sinks)
        {
            try { s.Send(packet); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { RuntimeLog.Error($"sink {s.SinkId}", ex); }
        }
    }

    public void Dispose()
    {
        _source.FrameArrived -= OnFrame;
        _cts.Cancel();
        _wake.Set();
        if (_thread.Join(TimeSpan.FromSeconds(10)))
        {
            _encoder?.Dispose();
            _scaler?.Dispose();
        }
        else
        {
            // Never close an encoder the thread may still be using; leaking it is the safe failure.
            RuntimeLog.Warn($"encode thread {_source.Key} {Quality.Name} did not stop; encoder left open");
        }
        lock (_gate)
        {
            _pending?.Dispose();
            _pending = null;
            _sinks.Clear();
        }
        _lease.Dispose();
        _wake.Dispose();
        _cts.Dispose();
    }
}

/// <summary>
/// Decodes one received stream into a frame feed (frames carry the DECODED flag and are never sendable).
/// Access units are handed from the socket thread to a dedicated decode thread so that decoding never
/// stalls packet reception (a stalled receive thread overflows the socket buffer and causes loss).
/// The hand-off queue is bounded; on overflow it is flushed and an IDR is requested, which bounds latency.
/// </summary>
public sealed class RemoteInputFeed : IFrameFeed, IDisposable
{
    private const int MaxQueued = 6;
    private readonly LatestFrameSlot _latest = new();
    private readonly object _gate = new();
    private readonly RollingStats _latencyMs = new();
    private readonly Queue<(byte[] Data, long Capture, long Sequence, long Epoch, bool Keyframe)> _queue = new();
    private readonly SemaphoreSlim _signal = new(0);
    private readonly Thread _thread;
    private H264Decoder? _decoder; // owned by the decode thread
    private long _decoderEpoch = -1;
    private readonly ulong _origin;
    private long _epoch;
    private volatile bool _disposed;
    private bool _waitKeyframe;
    private int _consecutiveFailures; // decode thread only

    public RemoteInputFeed(InputRef input, ulong origin)
    {
        Input = input;
        _origin = origin;
        _thread = new Thread(DecodeLoop) { IsBackground = true, Name = "decode " + input.CameraKey,
            Priority = Environment.ProcessorCount <= 2 ? ThreadPriority.Normal : ThreadPriority.AboveNormal };
        _thread.Start();
    }

    public InputRef Input { get; }
    public string Key => Input.ToString();
    public long LastFrameTimestamp => _latest.LastFrameTimestamp;
    public long FrameCount => _latest.FrameCount;
    public long DecodeFailures { get; private set; }
    public long QueueOverflows { get; private set; }
    public bool WaitingKeyframe { get { lock (_gate) return _waitKeyframe; } }
    internal volatile bool LowRate;
    public CodecDescription? Codec => _decoder?.Description;
    public (double P50, double P95, double Max, int Count) CaptureToDecodeMs => _latencyMs.Summary();

    /// <summary>Raised when the decoder needs an IDR (start, error, loss, overflow).</summary>
    public event Action? KeyframeNeeded;

    public VideoFrame? AcquireLatest() => _latest.Acquire();

    /// <summary>A browser without H.264 sends finished pictures. They must carry the received-video mark.</summary>
    internal void PublishDecoded(VideoFrame frame)
    {
        if (!frame.IsDerived) throw new ArgumentException("only received pictures", nameof(frame));
        if (!_disposed) Publish(frame);
    }

    /// <summary>The picture went from upright to lying or back (a phone was turned). Raised on the delivering thread.</summary>
    internal event Action? Turned;
    private int _upright = -1;

    private void Publish(VideoFrame frame)
    {
        var upright = frame.Height > frame.Width ? 1 : 0;
        var before = Interlocked.Exchange(ref _upright, upright);
        _latest.Publish(frame);
        if (before >= 0 && before != upright) Turned?.Invoke();
    }

    /// <summary>Called on the socket thread: copies and enqueues only.</summary>
    public void Push(ReadOnlySpan<byte> accessUnit, long capture100ns, long sequence, bool keyframe = false)
    {
        var requestKeyframe = false;
        lock (_gate)
        {
            if (_disposed) return;
            if (_waitKeyframe && !keyframe) return;
            // A complete IDR supersedes every queued dependency. Never flush a P-frame chain
            // without notifying the receiver outside the lock.
            if (keyframe)
            {
                _queue.Clear();
                _waitKeyframe = false;
            }
            else if (_queue.Count >= MaxQueued)
            {
                _queue.Clear();
                QueueOverflows++;
                _waitKeyframe = true;
                requestKeyframe = true;
            }
            if (!requestKeyframe) _queue.Enqueue((accessUnit.ToArray(), capture100ns, sequence, _epoch, keyframe));
        }
        if (requestKeyframe) KeyframeNeeded?.Invoke();
        else _signal.Release();
    }

    private void DecodeLoop()
    {
        try
        {
            while (true)
            {
                _signal.Wait();
                (byte[] Data, long Capture, long Sequence, long Epoch, bool Keyframe) item;
                long epoch;
                lock (_gate)
                {
                    if (_disposed) return;
                    epoch = _epoch;
                    if (!_queue.TryDequeue(out item)) item = default;
                }
                if (_decoder is not null && _decoderEpoch != epoch)
                {
                    _decoder.Dispose();
                    _decoder = null;
                }
                if (item.Data is null || item.Epoch != epoch) continue;
                if (_decoder is null)
                {
                    try
                    {
                        _decoder = new H264Decoder(_origin);
                    }
                    catch (NativeMediaException ex)
                    {
                        // e.g. hardware decoder sessions exhausted or device lost: back off, keep the thread alive.
                        DecodeFailures++;
                        RuntimeLog.Warn($"decoder create {Input} failed: {RuntimeLog.Describe(ex)}");
                        Thread.Sleep(500);
                        KeyframeNeeded?.Invoke();
                        continue;
                    }
                    var decoderEpoch = epoch;
                    _decoder.FrameDecoded += f =>
                    {
                        lock (_gate)
                        {
                            if (_disposed || _epoch != decoderEpoch) return;
                            Publish(f); // Finish before another browser takes its initial frame count.
                        }
                        _latencyMs.Add((MediaLibrary.Now100ns() - f.Capture100ns) / 10_000.0);
                    };
                    _decoderEpoch = epoch;
                    _consecutiveFailures = 0;
                }
                if (!_decoder.Decode(item.Data, item.Capture, item.Sequence) || _decoder.NeedsKeyframe)
                {
                    DecodeFailures++;
                    // A decoder that keeps failing (e.g. wedged after in-band resolution changes) is replaced.
                    // A failed recovery IDR is stronger evidence than another
                    // dependent frame missing its reference after a loss.
                    if (++_consecutiveFailures >= (item.Keyframe ? 2 : 8))
                    {
                        RuntimeLog.Warn($"decoder {Input} failed {_consecutiveFailures} times in a row: recreating");
                        _decoder.Dispose();
                        _decoder = null;
                        _consecutiveFailures = 0;
                    }
                    KeyframeNeeded?.Invoke();
                }
                else
                {
                    _consecutiveFailures = 0;
                }
            }
        }
        finally
        {
            _decoder?.Dispose();
            _decoder = null;
        }
    }

    /// <summary>New subscription for the same input: fresh decoder, but the last image stays until the new stream
    /// decodes (no black flash while recovering).</summary>
    public void RestartDecoder()
    {
        lock (_gate)
        {
            _queue.Clear();
            Interlocked.Increment(ref _epoch);
            _waitKeyframe = false;
        }
        if (!_disposed) _signal.Release();
    }

    /// <summary>Stream ended or interrupted: drop the image so the program shows "接続待ち" instead of a frozen frame.</summary>
    public void Reset()
    {
        lock (_gate)
        {
            _queue.Clear();
            Interlocked.Increment(ref _epoch);
            _waitKeyframe = false;
        }
        if (!_disposed) _signal.Release(); // lets the decode thread drop the old decoder
        _latest.Clear();
    }

    public void Dispose()
    {
        if (_disposed) return;
        Reset();
        lock (_gate) _disposed = true;
        _signal.Release();
        _thread.Join(2000);
        _latest.Dispose();
        _signal.Dispose();
    }
}
