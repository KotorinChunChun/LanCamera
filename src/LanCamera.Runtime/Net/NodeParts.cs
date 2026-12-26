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

    /// <summary>Kind of the local interface this connection leaves through (sent to the peer in the hello).</summary>
    public LocalLinkType LocalLink { get; set; } = LocalLinkType.Other;
}

/// <summary>The first sample after an outage includes the sequence gap from the outage itself.</summary>
internal sealed class TrafficContinuity
{
    private TimeSpan? _last;

    public bool Resumed(bool hasTraffic, TimeSpan now)
    {
        if (!hasTraffic) return false;
        var previous = _last;
        _last = now;
        return previous.HasValue && now - previous.Value >= TimeSpan.FromSeconds(1);
    }
}

/// <summary>Briefly drain an overloaded path, then resume on a decodable frame. State is per subscriber.</summary>
internal sealed class BurstRecovery
{
    private readonly TrafficContinuity _traffic = new();
    private long _lastLoss;
    private TimeSpan _lastCut = TimeSpan.FromSeconds(-3);
    private TimeSpan _requestAt;
    private bool _recovering;
    private TimeSpan _ignoreUntil;

    public void LowerQualityStarted(TimeSpan now) => _ignoreUntil = now + TimeSpan.FromMilliseconds(600);
    public bool IgnorePreviousRate(TimeSpan now) => now < _ignoreUntil;

    public bool Observe(ReceiverReport report, TimeSpan now)
    {
        var lost = report.CumulativeLost - _lastLoss;
        if (lost > 0) _lastLoss = report.CumulativeLost;
        if (_traffic.Resumed(report.ReceivedBitrateBps > 0, now)) return false;
        if (now < _ignoreUntil || lost < 24 || report.FractionLost < 0.4 || report.ReceivedBitrateBps <= 0) return false;
        return BeginDrain(now);
    }

    public bool BeginDrain(TimeSpan now)
    {
        if (_recovering || now - _lastCut < TimeSpan.FromSeconds(3)) return false;
        _recovering = true;
        _lastCut = now;
        _requestAt = now + TimeSpan.FromMilliseconds(160);
        return true;
    }

    public bool CanForward(TimeSpan now, bool keyframe, out bool request)
    {
        request = false;
        if (!_recovering) return true;
        if (now - _lastCut < TimeSpan.FromMilliseconds(160)) return false;
        if (keyframe)
        {
            _recovering = false;
            return true;
        }
        if (now >= _requestAt)
        {
            request = true;
            _requestAt = now + TimeSpan.FromMilliseconds(300);
        }
        return false;
    }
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
    private readonly BurstRecovery _recovery = new();
    private readonly long _created = Stopwatch.GetTimestamp();
    public bool IgnorePreviousRate => _recovery.IgnorePreviousRate(Stopwatch.GetElapsedTime(_created));

    // Caller holds Sync. The pending encoder can warm up during the drain.
    public void DrainForDownshift()
    {
        if (_recovery.BeginDrain(Stopwatch.GetElapsedTime(_created))) Sender.RetirePreviousFrames();
    }

    public void ObserveLoss(ReceiverReport report)
    {
        lock (Sync)
        {
            if (_recovery.Observe(report, Stopwatch.GetElapsedTime(_created)))
                Sender.RetirePreviousFrames();
        }
    }
    public string SinkId => $"{PeerId}/{Key}/{Generation}";

    /// <summary>Raised (outside locks) when a pending publisher took over; the argument is the released one.</summary>
    public event Action<Publication, StreamPublisher>? Switched;

    public IPacketSink SinkFor(StreamPublisher from) => new Adapter(this, from);

    public bool References(StreamPublisher p)
    {
        lock (Sync) return ReferenceEquals(Publisher, p) || ReferenceEquals(Pending, p);
    }

    // Take the publisher and rate in one snapshot. Pending has no feedback
    // of its own until its first IDR replaces the previous stream.
    public int? RateFor(StreamPublisher publisher)
    {
        lock (Sync) return ReferenceEquals(Publisher, publisher) ? Rate?.CurrentKbps : null;
    }

    private void OnPacket(StreamPublisher from, EncodedPacket packet)
    {
        StreamPublisher? released = null;
        lock (Sync)
        {
            if (!ReferenceEquals(from, Pending) && !ReferenceEquals(from, Publisher)) return;
            if (!_recovery.CanForward(Stopwatch.GetElapsedTime(_created), packet.Keyframe, out var request))
            {
                if (request) (Pending ?? Publisher)?.RequestKeyframe(force: true);
                return;
            }
            if (ReferenceEquals(from, Pending))
            {
                if (!packet.Keyframe) return;
                released = Publisher;
                if (released is not null && from.Quality.BitrateKbps < released.Quality.BitrateKbps)
                {
                    // The new IDR supersedes the entire previous dependency chain.
                    Sender.RetirePreviousFrames();
                    _recovery.LowerQualityStarted(Stopwatch.GetElapsedTime(_created));
                }
                Publisher = Pending;
                Pending = null;
                Rate = null; // the new quality starts its own rate control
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
/// The single decision point for how to reach one trusted peer. Every endpoint source (previous successful, the
/// peer's own hello, discovery, manual entry, broker hint) only adds candidates here; each connection round orders
/// them with <see cref="PathSelector.RankForConnect"/> from what is knowable before connecting (local interface kind
/// of the route, same subnet, measured RTT/loss while the endpoint was active, consecutive failures, last success)
/// and tries them in that order. Exponential back-off 200 ms .. 3 s; woken immediately on disconnect.
/// <para>
/// While connected the active endpoint's quality is recorded (heartbeat RTT, media loss). The path is changed only
/// after the current one failed: a make-before-break move to a better endpoint is not possible with the current
/// session design (media addresses are bound to the control connection at subscribe time, a second control
/// connection to the same peer is resolved by the duplicate tie-break and duplicate subscriptions are refused).
/// </para>
/// </summary>
internal sealed class PeerLink : IDisposable
{
    internal const int MaxEndpoints = 8;
    private const double RttWeight = 0.3;

    private readonly Func<bool> _isConnected;
    private readonly Func<IPEndPoint, CancellationToken, Task<ControlConnection>> _connect;
    private readonly Action<ControlConnection> _onConnected;
    private readonly IRouteInspector _routes;
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private readonly List<EndpointState> _endpoints = [];
    private readonly SemaphoreSlim _wake = new(0);
    private CancellationTokenSource? _cts;
    private long _seq;
    private EndpointState? _active;
    private IPAddress? _activeAddress;
    private bool _lastEndedByPathFailure;
    private long? _lastMediaFailure;
    private bool _switchRequested;
    private IPEndPoint? _preferredRetry;
    private string? _reason;

    public PeerLink(LanCameraNode node, string deviceId)
        : this(deviceId, () => node.Session(deviceId) is not null,
            (ep, ct) => ControlConnector.ConnectAsync(ep, node.Identity, node.Trust, deviceId, ct),
            c => node.OnConnected(c, initiatedBySelf: true), SystemRouteInspector.Instance, null)
    {
    }

    internal PeerLink(string deviceId, Func<bool> isConnected, Func<IPEndPoint, CancellationToken, Task<ControlConnection>> connect,
        Action<ControlConnection> onConnected, IRouteInspector routes, TimeProvider? time)
    {
        DeviceId = deviceId;
        _isConnected = isConnected;
        _connect = connect;
        _onConnected = onConnected;
        _routes = routes;
        _time = time ?? TimeProvider.System;
    }

    public string DeviceId { get; }
    public string? LastError { get; private set; }
    public long Attempts { get; private set; }

    /// <summary>Per-attempt timeout (tests shorten it).</summary>
    internal TimeSpan AttemptTimeout { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>Raised before each connection attempt with the endpoint (tests observe the order).</summary>
    internal event Action<IPEndPoint>? Attempting;

    public int CandidateCount
    {
        get { lock (_gate) return _endpoints.Count; }
    }

    /// <summary>Short Japanese reason of the last selection or switch, or null before the first one.</summary>
    public string? Reason
    {
        get { lock (_gate) return _reason; }
    }

    /// <summary>Candidates in the order the next round would try them.</summary>
    public string EndpointsText => string.Join(", ", Rank().Select(r => r.Candidate.Remote));

    public void AddEndpoint(string host, int port, EndpointSource source)
    {
        if (!IPAddress.TryParse(host, out var a)) return;
        AddEndpoint(new IPEndPoint(a, port), source);
    }

    public void AddEndpoint(IPEndPoint ep, EndpointSource source)
    {
        ArgumentNullException.ThrowIfNull(ep);
        lock (_gate)
        {
            var e = _endpoints.Find(x => x.Endpoint.Equals(ep));
            if (e is null)
            {
                e = new EndpointState(ep, source);
                _endpoints.Add(e);
            }
            else if (e.Source != EndpointSource.Manual)
            {
                e.Source = source; // a manual entry stays manual (never evicted)
            }
            e.Seq = ++_seq;
            while (_endpoints.Count > MaxEndpoints)
            {
                // Evict the weakest: never the active, last successful or manual one; most failures, then oldest.
                var victim = _endpoints
                    .Where(x => !x.LastSuccessful && x.Source != EndpointSource.Manual && !ReferenceEquals(x, _active))
                    .OrderByDescending(x => x.Failures).ThenBy(x => x.Seq).FirstOrDefault()
                    ?? _endpoints.Where(x => !ReferenceEquals(x, _active)).OrderBy(x => x.Seq).First();
                _endpoints.Remove(victim);
            }
        }
        Wake();
    }

    public void Wake()
    {
        if (_wake.CurrentCount == 0) _wake.Release();
    }

    /// <summary>Ranking of the current candidates (route lookups run outside the lock).</summary>
    internal IReadOnlyList<(ConnectCandidate Candidate, double Score, string? Excluded)> Rank()
    {
        List<(IPEndPoint Ep, EndpointSource Source, long Seq, bool Last, int Failures, PathMetrics? History)> snap;
        long newest;
        lock (_gate)
        {
            snap = [.. _endpoints.Select(e => (e.Endpoint, e.Source, e.Seq, e.LastSuccessful, e.Failures, e.History))];
            newest = _seq;
        }
        var candidates = new List<ConnectCandidate>(snap.Count);
        foreach (var e in snap)
        {
            var route = _routes.Inspect(e.Ep.Address);
            candidates.Add(new ConnectCandidate(e.Ep, route.Link, route.SameSubnet, e.Source, (int)(newest - e.Seq))
            {
                Routable = route.Routable,
                LastSuccessful = e.Last,
                ConsecutiveFailures = e.Failures,
                History = e.History,
                BreaksMeetingUplink = route.BreaksMeetingUplink,
            });
        }
        return PathSelector.RankForConnect(candidates);
    }

    /// <summary>The node accepted a session with this peer (outgoing from this link or incoming from the peer).</summary>
    public void SessionStarted(IPEndPoint remote, bool initiatedBySelf, LocalLinkType localLink)
    {
        ArgumentNullException.ThrowIfNull(remote);
        lock (_gate)
        {
            _activeAddress = remote.Address;
            _switchRequested = false;
            _active = initiatedBySelf ? _endpoints.Find(e => e.Endpoint.Equals(remote)) : _endpoints.Find(e => e.Endpoint.Address.Equals(remote.Address));
            if (!initiatedBySelf)
            {
                _reason = $"相手からの接続を使用（{PathSelector.LinkNameJa(localLink)}経由）";
                _lastEndedByPathFailure = false;
            }
        }
    }

    /// <summary>The session ended. A heartbeat timeout or I/O error counts as a failure of the path that carried it,
    /// so the next round prefers an alternative; an orderly close (peer restart, local stop) does not.</summary>
    public void SessionEnded(string reason)
    {
        lock (_gate)
        {
            var pathFailure = _switchRequested || reason is "heartbeat-timeout" or "io-error";
            _switchRequested = false;
            var a = _active ?? (_activeAddress is null ? null : _endpoints.Find(e => e.Endpoint.Address.Equals(_activeAddress)));
            if (pathFailure && a is not null) a.Failures++;
            _lastEndedByPathFailure = pathFailure;
            _active = null;
            _activeAddress = null;
        }
        Wake();
    }

    // A live control connection does not imply that UDP video is still arriving.
    // Do not interrupt a good feed for a single missing camera or an untested route.
    public bool TryMediaFailover()
    {
        IPAddress? active;
        lock (_gate)
        {
            active = _activeAddress;
            if (active is null || _switchRequested || _endpoints.Count < 2 ||
                (_lastMediaFailure is { } last && _time.GetElapsedTime(last) < TimeSpan.FromSeconds(20))) return false;
        }
        var next = Rank().FirstOrDefault(r => r.Excluded == null && r.Candidate.Routable &&
            !r.Candidate.Remote.Address.Equals(active) && r.Candidate.ConsecutiveFailures == 0).Candidate;
        if (next == null) return false;
        lock (_gate)
        {
            if (!active.Equals(_activeAddress) || _switchRequested) return false;
            _preferredRetry = next.Remote;
            _switchRequested = true;
            _lastMediaFailure = _time.GetTimestamp();
            _reason = "映像経路の停止を検出、代替経路に再接続中";
            return true;
        }
    }

    /// <summary>Heartbeat RTT of the active control connection (smoothed into the endpoint's record).</summary>
    public void ReportRtt(TimeSpan? rtt)
    {
        if (rtt is not { } r) return;
        lock (_gate)
        {
            var a = ActiveState();
            if (a is null) return;
            var old = a.History;
            var ms = r.TotalMilliseconds;
            var smoothed = old is null || double.IsNaN(old.RttMs) ? ms : (1 - RttWeight) * old.RttMs + RttWeight * ms;
            a.History = new PathMetrics(smoothed, double.NaN, old?.LossRate ?? double.NaN, double.NaN, null, _time.GetUtcNow());
        }
    }

    /// <summary>Media loss fraction received from this peer over the last interval.</summary>
    public void ReportLoss(double loss)
    {
        lock (_gate)
        {
            var a = ActiveState();
            if (a is null) return;
            var old = a.History;
            var smoothed = old is null || double.IsNaN(old.LossRate) ? loss : (1 - RttWeight) * old.LossRate + RttWeight * loss;
            a.History = new PathMetrics(old?.RttMs ?? double.NaN, double.NaN, smoothed, double.NaN, null, _time.GetUtcNow());
        }
    }

    private EndpointState? ActiveState()
    {
        if (_active is not null && _endpoints.Contains(_active)) return _active;
        if (_activeAddress is null) return null;
        // Incoming session: the peer's listener endpoint arrives later with its hello.
        _active = _endpoints.Find(e => e.Endpoint.Address.Equals(_activeAddress));
        return _active;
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
            if (_isConnected())
            {
                delay = TimeSpan.FromMilliseconds(200);
                try { await _wake.WaitAsync(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
                continue;
            }
            if (await RoundAsync(ct).ConfigureAwait(false)) continue;
            if (ct.IsCancellationRequested) return;
            try { await _wake.WaitAsync(delay, ct).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
            delay = TimeSpan.FromMilliseconds(Math.Min(3000, delay.TotalMilliseconds * 2));
        }
    }

    /// <summary>One connection round over the ranked candidates; true when connected.</summary>
    private async Task<bool> RoundAsync(CancellationToken ct)
    {
        var ranking = Rank();
        IPEndPoint? preferred;
        lock (_gate) { preferred = _preferredRetry; _preferredRetry = null; }
        if (preferred is not null)
            ranking = ranking.OrderByDescending(r => r.Candidate.Remote.Equals(preferred)).ToList();
        var excluded = ranking.Count(r => r.Excluded is not null);
        var failedBefore = 0;
        foreach (var (c, _, ex) in ranking)
        {
            if (ex is not null) continue;
            if (ct.IsCancellationRequested) return false;
            Attempts++;
            Attempting?.Invoke(c.Remote);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(AttemptTimeout);
            try
            {
                var conn = await _connect(c.Remote, timeout.Token).ConfigureAwait(false);
                OnAttemptSucceeded(c, failedBefore, excluded);
                _onConnected(conn);
                LastError = null;
                return true;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                LastError = "timeout";
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            catch (TransportAuthenticationException e)
            {
                LastError = "auth: " + e.Message;
            }
            catch (Exception e) when (e is System.Net.Sockets.SocketException or IOException or TransportProtocolException)
            {
                LastError = e.Message;
            }
            failedBefore++;
            lock (_gate)
            {
                var s = _endpoints.Find(x => x.Endpoint.Equals(c.Remote));
                if (s is not null) s.Failures++;
            }
        }
        if (excluded > 0 && failedBefore == 0)
            lock (_gate) _reason = $"会議回線を切る経路{excluded}件を除外";
        return false;
    }

    private void OnAttemptSucceeded(ConnectCandidate c, int failedBefore, int excluded)
    {
        lock (_gate)
        {
            var switched = _lastEndedByPathFailure && c.LastSuccessful is false;
            var text = (switched ? "切替（前の経路が切断）: " : "選択: ") + PathSelector.DescribeJa(c);
            if (failedBefore > 0) text += $"（上位{failedBefore}件は接続失敗）";
            if (excluded > 0) text += $"（会議回線を切る経路{excluded}件を除外）";
            _reason = text;
            _lastEndedByPathFailure = false;
            foreach (var e in _endpoints) e.LastSuccessful = false;
            var s = _endpoints.Find(x => x.Endpoint.Equals(c.Remote));
            if (s is not null)
            {
                s.LastSuccessful = true;
                s.Failures = 0;
            }
            _active = s;
            _activeAddress = c.Remote.Address;
        }
    }

    public void Dispose()
    {
        _cts?.Cancel();
        _cts?.Dispose();
    }

    private sealed class EndpointState(IPEndPoint endpoint, EndpointSource source)
    {
        public IPEndPoint Endpoint { get; } = endpoint;
        public EndpointSource Source { get; set; } = source;
        public long Seq { get; set; }
        public bool LastSuccessful { get; set; }
        public int Failures { get; set; }
        public PathMetrics? History { get; set; }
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
        _desired = node.ReceiveCeiling;
        _origin = 0xD000_0000_0000_0000UL | (ulong)(uint)input.GetHashCode();
        Feed = new RemoteInputFeed(input, _origin);
        Feed.KeyframeNeeded += () => Volatile.Read(ref _receiver)?.RequestKeyframe();
    }

    public InputRef Input { get; }
    public RemoteInputFeed Feed { get; }
    public TransitTrend Transit { get; private set; } = new();
    public long Generation { get; private set; }

    private long _qualityVersion;

    /// <summary>Why less than the wanted picture size is asked for; null: nothing lowers it.</summary>
    public string? Limit { get; set; }

    public void SetDesiredQuality(QualityProfile q, bool urgent, bool drain = false)
    {
        if (_desired == q && !urgent) return;
        if (!urgent) Interlocked.Exchange(ref _lastQualityAttempt, Stopwatch.GetTimestamp());
        _desired = q;
        var version = Interlocked.Increment(ref _qualityVersion);
        if (urgent) _ = ApplyQualityAsync(drain ? q : null);
        else _ = ApplySettledQualityAsync(version, _node.Stopping);
    }

    private async Task ApplySettledQualityAsync(long version, CancellationToken ct)
    {
        // Selecting, previewing and taking a source may happen in one short burst.
        // Subscribe immediately but do not spin up intermediate encoders for this burst.
        try
        {
            await Task.Delay(350, ct).ConfigureAwait(false);
            if (Interlocked.Read(ref _qualityVersion) == version && !_closed && !ct.IsCancellationRequested)
                await ApplyQualityAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (_closed || ct.IsCancellationRequested) { }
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
            var receiver = new MediaReceiver(_node.MediaSocket, senderEp, key,
                new MediaReceiverOptions { SlowTrainSignal = _node.SignalCongestion });
            var trend = new TransitTrend();
            Transit = trend;
            var clock = new CaptureClock();
            receiver.FrameReceived += f =>
            {
                var now = MediaLibrary.Now100ns();
                trend.Record(f.Sent100ns, now);
                Feed.Push(f.Data, clock.ToLocal(f.Capture100ns, now, session.Connection.RemoteClockOffset100ns), f.Sequence, f.Keyframe);
            };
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
            RuntimeLog.Warn($"subscribe {Input} failed: {RuntimeLog.Describe(ex)}");
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task ApplyQualityAsync(QualityProfile? drainTarget = null)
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
                ControlMessage.Create(MessageTypes.SetQuality, new SetQualityBody(Input.CameraKey, Generation, quality.Name, quality == drainTarget)),
                TimeSpan.FromSeconds(5), _node.Stopping).ConfigureAwait(false);
            if (resp.GetBody<SetQualityResultBody>()?.Ok == true) _active = quality;
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or ObjectDisposedException or TransportProtocolException or OperationCanceledException)
        {
            RuntimeLog.Warn($"quality {Input} failed: {RuntimeLog.Describe(ex)}");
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
    public bool MediaStalled => !_closed && Volatile.Read(ref _receiver) != null &&
        Stopwatch.GetElapsedTime(Math.Max(Feed.LastFrameTimestamp, Interlocked.Read(ref _subscribedAt))) >= TimeSpan.FromSeconds(3);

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

    public void RefreshAfterResume(long now)
    {
        var receiver = Volatile.Read(ref _receiver);
        if (_closed || receiver is null) return;
        Interlocked.Exchange(ref _subscribedAt, now);
        receiver.RequestKeyframe();
    }

    public MediaReceiverStats? ReceiverStats => Volatile.Read(ref _receiver)?.Stats;
    internal bool ConsumeSlowTrain() => Volatile.Read(ref _receiver)?.ConsumeSlowTrain() == true;

    internal TrafficContinuity Traffic { get; } = new();

    /// <summary>Previous sample for the per-peer path estimate (owned by the node's housekeeping loop).</summary>
    internal (long Generation, long Bytes, long Packets, long Lost, long Unrecovered, long Dropped) LastSample { get; set; }

    public RemoteInputView View()
    {
        var receiver = Volatile.Read(ref _receiver);
        var st = receiver?.Stats;
        var lat = Feed.CaptureToDecodeMs;
        return new RemoteInputView(Input, _node.NameOf(Input), _active?.Name ?? "-", receiver is not null, Feed.FrameCount,
            st?.PacketsLost ?? 0, st?.PacketsRecovered ?? 0, st?.FramesDropped ?? 0, lat.P50, lat.P95, _state,
            st?.FramesDelivered ?? 0, st?.PacketsReceived ?? 0, Feed.DecodeFailures, Feed.QueueOverflows, Feed.WaitingKeyframe, st?.KeyframeRequestsSent ?? 0, Limit);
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
