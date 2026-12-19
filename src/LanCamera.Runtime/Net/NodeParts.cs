using System.Diagnostics;
using System.Net;
using LanCamera.Core;
using LanCamera.Runtime.Media;
using LanCamera.Runtime.Native;
using LanCamera.Transport;

namespace LanCamera.Runtime.Net;

internal sealed class PeerSession(ControlConnection connection, bool initiatedBySelf)
{
    public ControlConnection Connection { get; } = connection;
    public bool InitiatedBySelf { get; } = initiatedBySelf;
    public int RemoteMediaPort { get; set; }
    public PathKind PathKind { get; set; } = PathKind.Unknown;
}

/// <summary>
/// One delivery of a local input to one subscriber; separately encrypted (own MediaSender and key).
/// A quality switch is make-before-break inside the sender: the new publisher is attached as pending and
/// packets keep coming from the old one until the new one emits its first keyframe; then the old one is
/// released. The receiver sees one continuous stream (same SSRC and generation).
/// </summary>
internal sealed class Publication(string peerId, string key, long generation, MediaSender sender, QualityProfile quality)
{
    /// <summary>
    /// Guards <see cref="Publisher"/>, <see cref="Pending"/>, <see cref="Quality"/> and the send path. The node
    /// takes its own gate first and this one second; the packet path takes only this one.
    /// </summary>
    public object Sync { get; } = new();

    public string PeerId { get; } = peerId;
    public string Key { get; } = key;
    public long Generation { get; } = generation;
    public MediaSender Sender { get; } = sender;
    public QualityProfile Quality { get; set; } = quality;
    public StreamPublisher? Publisher { get; set; }
    public StreamPublisher? Pending { get; set; }
    public BitrateState? Rate { get; set; }
    public TimeSpan LastRateChange { get; set; } = TimeSpan.MinValue / 2;
    public ReceiverReport? LastReport { get; set; }
    public string SinkId => $"{PeerId}/{Key}/{Generation}";

    /// <summary>Raised (outside locks) when a pending publisher took over; the argument is the released one.</summary>
    public event Action<Publication, StreamPublisher>? Switched;

    public IPacketSink SinkFor(StreamPublisher from) => new Adapter(this, from);

    public bool References(StreamPublisher p)
    {
        lock (Sync) return ReferenceEquals(Publisher, p) || ReferenceEquals(Pending, p);
    }

    private void OnPacket(StreamPublisher from, EncodedPacket packet)
    {
        StreamPublisher? released = null;
        lock (Sync)
        {
            if (ReferenceEquals(from, Pending))
            {
                if (!packet.Keyframe) return;
                released = Publisher;
                Publisher = Pending;
                Pending = null;
                Rate = null; // the new quality starts its own rate control
            }
            else if (!ReferenceEquals(from, Publisher))
            {
                return;
            }
            // Sent under the lock: an old publisher's P-frame can never follow the new one's IDR.
            Sender.SendFrame(packet.Data, packet.Capture100ns, packet.Sequence, packet.Keyframe);
        }
        if (released is not null) Switched?.Invoke(this, released);
    }

    private sealed class Adapter(Publication owner, StreamPublisher from) : IPacketSink
    {
        public string SinkId => owner.SinkId;
        public void Send(EncodedPacket packet) => owner.OnPacket(from, packet);
    }
}

/// <summary>
/// Keeps trying to connect to one trusted peer: last/manual endpoints first, then discovered and
/// broker-provided ones. Exponential back-off 200 ms .. 3 s; woken immediately on disconnect.
/// </summary>
internal sealed class PeerLink : IDisposable
{
    private readonly LanCameraNode _node;
    private readonly object _gate = new();
    private readonly List<IPEndPoint> _endpoints = [];
    private readonly SemaphoreSlim _wake = new(0);
    private CancellationTokenSource? _cts;

    public PeerLink(LanCameraNode node, string deviceId)
    {
        _node = node;
        DeviceId = deviceId;
    }

    public string DeviceId { get; }
    public string? LastError { get; private set; }
    public long Attempts { get; private set; }

    public string EndpointsText
    {
        get { lock (_gate) return string.Join(", ", _endpoints); }
    }

    public void AddEndpoint(string host, int port)
    {
        if (!IPAddress.TryParse(host, out var a)) return;
        AddEndpoint(new IPEndPoint(a, port));
    }

    public void AddEndpoint(IPEndPoint ep)
    {
        lock (_gate)
        {
            _endpoints.RemoveAll(e => e.Equals(ep));
            _endpoints.Insert(0, ep);
            if (_endpoints.Count > 8) _endpoints.RemoveAt(_endpoints.Count - 1);
        }
        Wake();
    }

    public void Wake()
    {
        if (_wake.CurrentCount == 0) _wake.Release();
    }

    public void Start(CancellationToken stopping)
    {
        _cts = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        _ = Task.Run(() => LoopAsync(_cts.Token), CancellationToken.None);
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        var delay = TimeSpan.FromMilliseconds(200);
        while (!ct.IsCancellationRequested)
        {
            if (_node.Session(DeviceId) is not null)
            {
                delay = TimeSpan.FromMilliseconds(200);
                try { await _wake.WaitAsync(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
                continue;
            }
            IPEndPoint[] eps;
            lock (_gate) eps = [.. _endpoints];
            var connected = false;
            foreach (var ep in eps)
            {
                if (ct.IsCancellationRequested) return;
                Attempts++;
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(3));
                try
                {
                    var conn = await ControlConnector.ConnectAsync(ep, _node.Identity, _node.Trust, DeviceId, timeout.Token).ConfigureAwait(false);
                    _node.OnConnected(conn, initiatedBySelf: true);
                    LastError = null;
                    lock (_gate)
                    {
                        _endpoints.Remove(ep);
                        _endpoints.Insert(0, ep);
                    }
                    connected = true;
                    break;
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    LastError = "timeout";
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (TransportAuthenticationException ex)
                {
                    LastError = "auth: " + ex.Message;
                }
                catch (Exception ex) when (ex is System.Net.Sockets.SocketException or IOException or TransportProtocolException)
                {
                    LastError = ex.Message;
                }
            }
            if (connected) continue;
            try { await _wake.WaitAsync(delay, ct).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
            delay = TimeSpan.FromMilliseconds(Math.Min(3000, delay.TotalMilliseconds * 2));
        }
    }

    public void Dispose()
    {
        _cts?.Cancel();
        _cts?.Dispose();
    }
}

/// <summary>
/// Receiver-side state of one wanted remote input: subscription (generation, key), the media receiver and the
/// decoded feed. A new subscription always gets a new generation; frames of an old generation are discarded by
/// the transport. On detach the feed is cleared so the compositor shows "接続待ち" for that slot only.
/// </summary>
internal sealed class RemoteInput : IDisposable
{
    private readonly LanCameraNode _node;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly ulong _origin;
    private MediaReceiver? _receiver;
    private volatile QualityProfile _desired = QualityProfile.P1080;
    private volatile QualityProfile? _active;
    private string _state = "待機";
    private long _lastResubscribeAttempt;
    private long _subscribedAt;
    private long _lastQualityAttempt;
    private volatile bool _closed;

    public RemoteInput(LanCameraNode node, InputRef input)
    {
        _node = node;
        Input = input;
        _origin = 0xD000_0000_0000_0000UL | (ulong)(uint)input.GetHashCode();
        Feed = new RemoteInputFeed(input, _origin);
        Feed.KeyframeNeeded += () => Volatile.Read(ref _receiver)?.RequestKeyframe();
    }

    public InputRef Input { get; }
    public RemoteInputFeed Feed { get; }
    public long Generation { get; private set; }

    public void SetDesiredQuality(QualityProfile q)
    {
        if (_desired == q) return;
        _desired = q;
        _ = ApplyQualityAsync();
    }

    public async Task EnsureSubscribedAsync()
    {
        if (_closed) return;
        await _lock.WaitAsync(_node.Stopping).ConfigureAwait(false);
        try
        {
            if (_closed || _receiver is not null) return;
            var session = _node.Session(Input.DeviceId);
            if (session is null) { _state = "接続待ち"; return; }
            if (!_node.PeerAdvertises(Input)) { _state = "相手側で未提供"; return; }
            _lastResubscribeAttempt = Stopwatch.GetTimestamp();
            var quality = _desired;
            var receiverPort = _node.MediaSocket.LocalEndPoint.Port;
            var req = ControlMessage.Create(MessageTypes.Subscribe, new SubscribeBody(Input.CameraKey, quality.Name, receiverPort));
            var resp = await session.Connection.RequestAsync(req, TimeSpan.FromSeconds(5), _node.Stopping).ConfigureAwait(false);
            var body = resp.GetBody<SubscribeResultBody>();
            if (body is null || !body.Ok || body.Key is null || body.Salt is null)
            {
                _state = "拒否: " + (body?.Reason ?? "応答なし");
                RuntimeLog.Info($"subscribe {Input} rejected: {body?.Reason}");
                return;
            }
            if (_closed)
            {
                // Closed while the request was in flight: do not leave the sender streaming to us.
                await SendUnsubscribe(session, body.Generation).ConfigureAwait(false);
                return;
            }
            if (body.SenderMediaPort is <= 0 or > 65535)
            {
                _state = "拒否: 不正な応答";
                await SendUnsubscribe(session, body.Generation).ConfigureAwait(false);
                return;
            }
            var key = new MediaKey(body.Ssrc, body.Key, body.Salt, (int)(body.Generation & 0x7FFFFFFF));
            var senderEp = new IPEndPoint(session.Connection.RemoteEndPoint.Address, body.SenderMediaPort);
            var receiver = new MediaReceiver(_node.MediaSocket, senderEp, key, new MediaReceiverOptions());
            receiver.FrameReceived += f => Feed.Push(f.Data, f.Capture100ns, f.Sequence, f.Keyframe);
            Generation = body.Generation;
            _active = quality;
            _subscribedAt = Stopwatch.GetTimestamp();
            Volatile.Write(ref _receiver, receiver);
            _state = "受信中";
            receiver.RequestKeyframe();
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or ObjectDisposedException or TransportProtocolException or OperationCanceledException
            or ArgumentException or InvalidOperationException or System.Security.Cryptography.CryptographicException)
        {
            _state = "要求失敗";
            RuntimeLog.Warn($"subscribe {Input} failed: {ex.Message}");
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task ApplyQualityAsync()
    {
        if (_closed) return;
        await _lock.WaitAsync(_node.Stopping).ConfigureAwait(false);
        try
        {
            var quality = _desired; // capture once: _desired may change while the request is in flight
            if (_closed || _receiver is null || _active == quality) return;
            var session = _node.Session(Input.DeviceId);
            if (session is null) return;
            _lastQualityAttempt = Stopwatch.GetTimestamp();
            var resp = await session.Connection.RequestAsync(
                ControlMessage.Create(MessageTypes.SetQuality, new SetQualityBody(Input.CameraKey, Generation, quality.Name)),
                TimeSpan.FromSeconds(5), _node.Stopping).ConfigureAwait(false);
            if (resp.GetBody<SetQualityResultBody>()?.Ok == true) _active = quality;
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or ObjectDisposedException or TransportProtocolException or OperationCanceledException)
        {
            RuntimeLog.Warn($"quality {Input} failed: {ex.Message}");
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>Connection lost / subscription ended: drop the receiver and the image.</summary>
    public void Detach(string reason)
    {
        var r = Interlocked.Exchange(ref _receiver, null);
        r?.Dispose();
        _active = null;
        Feed.Reset();
        _state = reason == "revoked" ? "解除済み" : "接続待ち";
    }

    /// <summary>
    /// Called every second. Escalation for a subscribed input: keyframe request after 1 s without a decoded
    /// frame, a completely fresh subscription and decoder after 4 s. "Without a frame" counts from the later of
    /// the last decoded frame and the subscription start, so a stream that never decoded is also recovered.
    /// </summary>
    public void Watchdog()
    {
        if (_closed) return;
        var receiver = Volatile.Read(ref _receiver);
        if (receiver is null)
        {
            if (_node.Session(Input.DeviceId) is not null && Stopwatch.GetElapsedTime(_lastResubscribeAttempt) > TimeSpan.FromSeconds(2))
                _ = EnsureSubscribedAsync();
            return;
        }
        var last = Math.Max(Feed.LastFrameTimestamp, Interlocked.Read(ref _subscribedAt));
        var stalled = Stopwatch.GetElapsedTime(last);
        if (stalled > TimeSpan.FromSeconds(4) && _node.Session(Input.DeviceId) is not null
            && Stopwatch.GetElapsedTime(_lastResubscribeAttempt) > TimeSpan.FromSeconds(4))
        {
            _state = "再接続中";
            RuntimeLog.Warn($"input {Input} stalled for {stalled.TotalSeconds:0.0} s: re-subscribing with a new decoder");
            _ = ResubscribeAsync();
        }
        else if (stalled > TimeSpan.FromSeconds(1))
        {
            _state = "映像停止";
            receiver.RequestKeyframe();
        }
        else
        {
            _state = "受信中";
            // A failed or superseded quality request is retried here.
            if (_active != _desired && Stopwatch.GetElapsedTime(_lastQualityAttempt) > TimeSpan.FromSeconds(2)) _ = ApplyQualityAsync();
        }
    }

    public MediaReceiverStats? ReceiverStats => Volatile.Read(ref _receiver)?.Stats;

    /// <summary>Previous sample for the per-peer path estimate (owned by the node's housekeeping loop).</summary>
    internal (long Generation, long Bytes, long Packets, long Lost) LastSample { get; set; }

    public RemoteInputView View()
    {
        var receiver = Volatile.Read(ref _receiver);
        var st = receiver?.Stats;
        var lat = Feed.CaptureToDecodeMs;
        return new RemoteInputView(Input, _node.NameOf(Input), _active?.Name ?? "-", receiver is not null, Feed.FrameCount,
            st?.PacketsLost ?? 0, st?.PacketsRecovered ?? 0, st?.FramesDropped ?? 0, lat.P50, lat.P95, _state,
            st?.FramesDelivered ?? 0, st?.PacketsReceived ?? 0, Feed.DecodeFailures, Feed.QueueOverflows, Feed.WaitingKeyframe, st?.KeyframeRequestsSent ?? 0);
    }

    /// <summary>Fresh subscription: new generation and keys, and (via the feed epoch) a new decoder. The last image
    /// is kept on screen until the new stream decodes.</summary>
    private async Task ResubscribeAsync()
    {
        _lastResubscribeAttempt = Stopwatch.GetTimestamp();
        var session = _node.Session(Input.DeviceId);
        long gen;
        await _lock.WaitAsync(_node.Stopping).ConfigureAwait(false);
        try
        {
            gen = Generation;
            var r = Interlocked.Exchange(ref _receiver, null);
            r?.Dispose();
            _active = null;
            Feed.RestartDecoder();
        }
        finally
        {
            _lock.Release();
        }
        if (session is not null && gen != 0) await SendUnsubscribe(session, gen).ConfigureAwait(false);
        await EnsureSubscribedAsync().ConfigureAwait(false);
    }

    private async Task SendUnsubscribe(PeerSession session, long gen)
    {
        try { await session.Connection.SendAsync(ControlMessage.Create(MessageTypes.Unsubscribe, new UnsubscribeBody(Input.CameraKey, gen)), CancellationToken.None).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or TransportProtocolException) { }
    }

    public async Task CloseAsync()
    {
        _closed = true;
        var session = _node.Session(Input.DeviceId);
        // Wait for an in-flight subscribe so its result is seen as closed (bounded: requests time out in 5 s).
        var locked = await _lock.WaitAsync(TimeSpan.FromSeconds(6)).ConfigureAwait(false);
        long gen;
        try
        {
            gen = Generation;
            Detach("closed");
        }
        finally
        {
            if (locked) _lock.Release();
        }
        if (session is not null && gen != 0) await SendUnsubscribe(session, gen).ConfigureAwait(false);
        Feed.Dispose();
        // The semaphore is not disposed: fire-and-forget callers may still release it.
    }

    public void Dispose()
    {
        _closed = true;
        Interlocked.Exchange(ref _receiver, null)?.Dispose();
    }
}
