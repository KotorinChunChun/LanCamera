using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using LanCamera.Core;
using LanCamera.Runtime.Media;
using LanCamera.Runtime.Native;
using LanCamera.Transport;

namespace LanCamera.Runtime.Net;

/// <summary>
/// One logical LanCamera terminal (sender, receiver or both). Owns identity, trust, local inputs,
/// publications, received inputs, the switcher and the compositor. The desktop app, the CLI and the
/// local test lab all drive this class.
/// </summary>
public sealed partial class LanCameraNode : IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly CancellationTokenSource _cts = new();
    private volatile bool _stopping;
    private readonly ConcurrentDictionary<string, PeerSession> _sessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, PeerLink> _links = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Key, string Quality), StreamPublisher> _publishers = [];
    private readonly EncoderPool _encoders = new();
    private readonly Dictionary<(string Peer, string Key), Publication> _publications = [];
    private readonly Dictionary<InputRef, RemoteInput> _remote = [];
    private readonly Dictionary<string, IDisposable> _localLeases = [];
    private readonly HashSet<InputRef> _wanted = [];
    private readonly ConcurrentDictionary<string, IReadOnlyList<AdvertisedInput>> _peerInputs = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _peerCamerasOff = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _peerRoles = new(StringComparer.Ordinal);
    private ControlListener? _listener;
    private MediaSocket? _media;
    private Task? _housekeeping;
    private readonly SemaphoreSlim _congestion = new(0, 1);
    internal void SignalCongestion()
    {
        try { _congestion.Release(); }
        catch (SemaphoreFullException) { } // another input already woke the loop
        catch (ObjectDisposedException) { }
    }

    public LanCameraNode(string dataDirectory, NodeProfile profile, ISecretProtector? protector = null)
    {
        DataDirectory = dataDirectory;
        Profile = profile.Validate();
        Protector = protector ?? new DpapiSecretProtector("LanCamera.Node.v1");
        Directory.CreateDirectory(dataDirectory);
        ProfilePath = Path.Combine(dataDirectory, "profile.json");
        SendingStopped = Profile.SendingStopped;
        Identity = DeviceIdentity.LoadOrCreate(Path.Combine(dataDirectory, "identity"), Profile.Name, Protector);
        Trust = TrustStore.Load(Path.Combine(dataDirectory, "trust.dat"), Protector);
        Trust.PeerRevoked += OnPeerRevoked;
        if (Profile.ReceivePeers is null)
        {
            // Written at once: a PC registered from now on must not be taken for an older one at the next start.
            Profile = Profile with { ReceivePeers = [.. Trust.Peers.Select(p => p.DeviceId)] };
            try { Profile.Save(ProfilePath); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { RuntimeLog.Warn($"settings not saved: {RuntimeLog.Describe(ex)}"); }
        }
        Subscriptions = new SubscriptionRegistry(Identity.DeviceId);
        Sources = new LocalSourceManager(Profile.TestProfile, // test generators are never sendable outside test profiles
            Profile.AllowedCameraKeys, OriginBase(Identity.DeviceId), Profile.DisabledCameraKeys) { TestSourcesAllowed = Profile.TestSourcesAllowed };
        Scenes = new SceneStore(Path.Combine(dataDirectory, "scenes.json"));
        Scenes.Load();
        if (Profile.Role != NodeRole.Sender)
        {
            Switcher = new Switcher(Switcher.EmptyScene with { Transition = Transition.DefaultFade }, Scenes, i => Composition?.IsReady(i) ?? false)
                { Instant = IsDisplay || !Profile.ConfirmBeforeProgram }; // nobody could confirm on a display
            Composition = new CompositionEngine(Switcher, new CompositionOptions { OutputChannel = Profile.OutputChannel });
            Switcher.StateChanged += snap =>
            {
                // Whatever placed an input in the preview (desktop, hotkey, phone, API) is received now so the
                // following Take is ready, and whatever is on program (or fading in/out) keeps being received even
                // if the user unticks it (review R1).
                var scene = SceneInputs(snap);
                bool changed;
                lock (_gate)
                {
                    changed = !scene.SetEquals(_sceneInputs);
                    if (changed) _sceneInputs = scene;
                }
                if (changed)
                {
                    // A finished fade releases inputs from the render clock: closing a camera there would stall the output.
                    if (Composition!.IsRenderThread) ApplySoon(); else ApplyWanted();
                }
                ReplanQuality();
                SaveOutputSoon();
            };
        }
    }

    public string DataDirectory { get; }
    public string ProfilePath { get; }
    public NodeProfile Profile { get; private set; }
    public ISecretProtector Protector { get; }
    public DeviceIdentity Identity { get; }
    public TrustStore Trust { get; }
    public SubscriptionRegistry Subscriptions { get; }
    public LocalSourceManager Sources { get; }
    public SceneStore Scenes { get; }
    public Switcher? Switcher { get; }
    public CompositionEngine? Composition { get; }
    public IPEndPoint? ControlEndPoint => _listener?.LocalEndPoint;
    public IPEndPoint? MediaEndPoint => _media?.LocalEndPoint;
    private volatile bool _sendingStopped;
    public bool SendingStopped { get => _sendingStopped; private set => _sendingStopped = value; }
    private int _browserViews;
    public bool SendingBrowserVideo => !SendingStopped && Volatile.Read(ref _browserViews) > 0;
    internal void AddBrowserView() => Interlocked.Increment(ref _browserViews);
    internal void RemoveBrowserView() => Interlocked.Decrement(ref _browserViews);
    /// <summary>Passes phones of the SharePoint page on to the browser control of this app; null where none are received.</summary>
    public IceRelay? Relay { get; private set; }

    /// <summary>Raised when peers, inputs or publications change (UI refresh).</summary>
    public event Action? Changed;

    private void BindPorts()
    {
        try
        {
            _media = new MediaSocket(new IPEndPoint(Profile.BindAddress, Profile.MediaPort), Profile.TestProfile);
        }
        catch (SocketException ex) when (PortUnavailableException.IsBindFailure(ex))
        {
            RuntimeLog.Warn($"media port {Profile.MediaPort}/udp unavailable: {ex.SocketErrorCode}");
            throw new PortUnavailableException("UDP", Profile.MediaPort, "映像通信", ex);
        }
        var listener = new ControlListener(Identity, Trust, new ControlListenerOptions
        {
            BindAddress = Profile.BindAddress,
            Port = Profile.ControlPort,
            LoopbackOnly = Profile.TestProfile,
        });
        try
        {
            listener.Start();
        }
        catch (SocketException ex) when (PortUnavailableException.IsBindFailure(ex))
        {
            RuntimeLog.Warn($"control port {Profile.ControlPort}/tcp unavailable: {ex.SocketErrorCode}");
            listener.DisposeAsync().AsTask().GetAwaiter().GetResult();
            _media.Dispose();
            _media = null;
            throw new PortUnavailableException("TCP", Profile.ControlPort, "端末間の制御通信", ex);
        }
        if (Composition is not null && !IsDisplay) Relay = new IceRelay(_media);
        listener.Accepted += conn => { OnConnected(conn, initiatedBySelf: false); return Task.CompletedTask; };
        _listener = listener;
        RuntimeLog.Info($"listening control={_listener.LocalEndPoint} media={_media.LocalEndPoint}");
    }

    private static ulong OriginBase(string deviceId) => (ulong)Convert.ToUInt32(deviceId[..8], 16) << 32;

    public async Task StartAsync()
    {
        MediaLibrary.EnsureInitialized();
        RuntimeLog.Info($"node start name={Profile.Name} id={Identity.DeviceId[..8]} role={Profile.Role} test={Profile.TestProfile}");
        // Ports first: a second instance (or another program) on a fixed port must fail before any camera is
        // opened or encoder started, with a message that names the port.
        BindPorts();
        if (OpensCameras) Sources.RefreshCameras();
        foreach (var t in IsDisplay ? [] : Profile.TestSources)
            Sources.AddTestSource(new TestSourceSpec(t.Index, t.Width, t.Height, t.Fps, (ushort)((Convert.ToUInt16(Identity.DeviceId[..4], 16) & 0xFF00) | t.Index), t.Label));
        Sources.SourcesChanged += OnSourcesChanged;

        Composition?.Start();
        StartVirtualCamera();
        RestoreOutput(); // what was used last time, with order, layout and crops (v0.1.0)
        foreach (var (id, ep) in LoadKnownEndpoints())
            if (Trust.TryGet(id, out _)) EnsureLink(id).AddEndpoint(ep, EndpointSource.Known);
        foreach (var p in Profile.ManualPeers) EnsureLink(p.DeviceId).AddEndpoint(p.Host, p.Port, EndpointSource.Manual);
        foreach (var peer in Trust.Peers) EnsureLink(peer.DeviceId);
        ApplyWanted();
        // Warm the fallback encoder too, so congestion recovery need not wait for hardware startup.
        if (SendsCameras && Sources.Sources.Count > 0)
            _encoders.Warm(Environment.ProcessorCount <= 2 ? [QualityProfile.Thumb] : [QualityProfile.P1080, QualityProfile.P720, QualityProfile.Thumb],
                Sources.Sources.Count(s => s.Usable && Sources.Sendable(s.Key)?.Allowed == true));
        StartDiscovery();
        await StartBrokerAsync().ConfigureAwait(false);
        _housekeeping = Task.Run(() => HousekeepingLoop(_cts.Token));
    }

    // ------------------------------------------------------------------ pairing / peers

    public PairingWindow OpenPairing(TimeSpan lifetime) => _listener!.Pairing.Open(lifetime, PeerPermissions.ViewStreams | PeerPermissions.Ptz);

    public void ClosePairing() => _listener?.Pairing.Close();

    public Task<TrustedPeer> PairWithAsync(string host, int port, string pin, CancellationToken ct) => PairAsync(host, port, pin, new ControlConnectorOptions(), ct);

    private async Task<TrustedPeer> PairAsync(string host, int port, string pin, ControlConnectorOptions options, CancellationToken ct)
    {
        var ep = Resolve(host, port);
        var peer = await ControlConnector.PairAsync(ep, Identity, Trust, pin, PeerPermissions.ViewStreams | PeerPermissions.Ptz, options, ct).ConfigureAwait(false);
        AddManualPeer(peer.DeviceId, host, port);
        return peer;
    }

    public void AddManualPeer(string deviceId, string host, int port)
    {
        _ = Resolve(host, port); // validates loopback confinement in test profiles
        lock (_gate)
        {
            var peers = Profile.ManualPeers.Where(p => p.DeviceId != deviceId).Append(new PeerEndpoint(deviceId, host, port)).ToList();
            Profile = Profile with { ManualPeers = peers };
            Profile.Save(ProfilePath);
        }
        EnsureLink(deviceId).AddEndpoint(host, port, EndpointSource.Manual);
        Changed?.Invoke();
    }

    /// <summary>Test profile only: impairs this node's outgoing media (loss, delay, jitter, bottleneck, blackout).</summary>
    public void SetSendImpairment(ImpairmentOptions? options)
    {
        if (!Profile.TestProfile) throw new InvalidOperationException("impairment is available only in test profiles");
        _media!.SendImpairment = options;
        RuntimeLog.Info($"impairment {(options is null ? "off" : $"loss={options.LossRate:P1} delay={options.Delay.TotalMilliseconds}ms jitter={options.Jitter.TotalMilliseconds}ms bw={options.BandwidthKbps}kbps")}");
    }

    /// <summary>Changes persisted settings; settings that affect listeners take effect on the next start.</summary>
    public void UpdateProfile(Func<NodeProfile, NodeProfile> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        lock (_gate)
        {
            var updated = change(Profile).Validate();
            updated.Save(ProfilePath);
            Profile = updated;
        }
        Changed?.Invoke();
    }

    /// <summary>The name shown here and on the connected devices, now and after the next start. False: not a usable name.</summary>
    public bool Rename(string name)
    {
        var clean = SafeText(name?.Trim());
        if (clean == "-") return false;
        if (clean == Profile.Name) return true;
        Identity.DisplayName = clean;
        UpdateProfile(p => p with { Name = clean });
        foreach (var s in _sessions.Values) _ = SendHelloAsync(s);
        return true;
    }

    public bool RevokePeer(string deviceId)
    {
        var removed = Trust.Remove(deviceId); // PeerRevoked closes the session
        lock (_gate)
        {
            Profile = Profile with { ManualPeers = Profile.ManualPeers.Where(p => p.DeviceId != deviceId).ToList(),
                PtzPeers = Profile.PtzPeers.Where(id => id != deviceId).ToList(),
                ReceivePeers = Profile.ReceivePeers?.Where(id => id != deviceId).ToList(),
                ProgramPeers = Profile.ProgramPeers.Where(id => id != deviceId).ToList(),
                DisplaySource = Profile.DisplaySource == deviceId ? null : Profile.DisplaySource };
            Profile.Save(ProfilePath);
        }
        _peerInputs.TryRemove(deviceId, out _);
        ForgetInputs(i => i.DeviceId == deviceId);
        if (_links.TryRemove(deviceId, out var link)) link.Dispose();
        if (_known.TryRemove(deviceId, out _))
        {
            try { AtomicFile.WriteAllText(KnownEndpointsPath, System.Text.Json.JsonSerializer.Serialize(_known.ToDictionary(k => k.Key, k => k.Value.ToString()))); }
            catch (IOException ex) { RuntimeLog.Warn($"known endpoints not saved: {RuntimeLog.Describe(ex)}"); }
        }
        Changed?.Invoke();
        return removed;
    }

    private IPEndPoint Resolve(string host, int port)
    {
        if (!IPAddress.TryParse(host, out var addr))
        {
            if (Profile.TestProfile) throw new InvalidOperationException("test profile: only literal loopback addresses");
            addr = Dns.GetHostAddresses(host).First(a => a.AddressFamily is System.Net.Sockets.AddressFamily.InterNetwork or System.Net.Sockets.AddressFamily.InterNetworkV6);
        }
        if (Profile.TestProfile && !IPAddress.IsLoopback(addr)) throw new InvalidOperationException("test profile: loopback only");
        return new IPEndPoint(addr, port);
    }

    public IReadOnlyList<PeerView> Peers()
    {
        var list = new List<PeerView>();
        foreach (var t in Trust.Peers)
        {
            _sessions.TryGetValue(t.DeviceId, out var s);
            _links.TryGetValue(t.DeviceId, out var link);
            list.Add(new PeerView(t.DeviceId, t.DisplayName, s is not null && !s.Connection.IsClosed,
                s?.Connection.RemoteEndPoint.ToString() ?? link?.EndpointsText ?? "", s?.PathKind.ToString() ?? "",
                s?.Connection.LastRtt?.TotalMilliseconds, _peerInputs.GetValueOrDefault(t.DeviceId) ?? [], link?.LastError,
                link?.CandidateCount ?? 0, link?.Reason, _peerCamerasOff.TryGetValue(t.DeviceId, out var off) ? off : null, _peerRoles.GetValueOrDefault(t.DeviceId), IsReceiving(t.DeviceId)));
        }
        return list;
    }

    private PeerLink EnsureLink(string deviceId)
    {
        if (deviceId == Identity.DeviceId) throw new InvalidOperationException("self");
        return _links.GetOrAdd(deviceId, id =>
        {
            var l = new PeerLink(this, id);
            l.Start(_cts.Token);
            return l;
        });
    }

    private void OnPeerRevoked(TrustedPeer peer)
    {
        RuntimeLog.Info($"peer revoked {peer.DeviceId[..8]}");
        if (_sessions.TryRemove(peer.DeviceId, out var s)) _ = s.Connection.DisposeAsync().AsTask();
        EndPeer(peer.DeviceId, "revoked");
    }

    // ------------------------------------------------------------------ connections

    internal void OnConnected(ControlConnection conn, bool initiatedBySelf)
    {
        var peerId = conn.RemoteDeviceId;
        if (peerId == Identity.DeviceId)
        {
            _ = conn.DisposeAsync().AsTask();
            return;
        }
        var session = new PeerSession(conn, initiatedBySelf);
        // Duplicate connection tie-break: keep the one initiated by the lower device id (both sides agree).
        var existing = _sessions.GetValueOrDefault(peerId);
        if (existing is not null && !existing.Connection.IsClosed)
        {
            var existingInitiator = existing.InitiatedBySelf ? Identity.DeviceId : peerId;
            var newInitiator = initiatedBySelf ? Identity.DeviceId : peerId;
            var keepNew = string.CompareOrdinal(newInitiator, existingInitiator) < 0;
            if (!keepNew)
            {
                _ = conn.DisposeAsync().AsTask();
                return;
            }
            _sessions[peerId] = session;
            _ = existing.Connection.DisposeAsync().AsTask();
        }
        else
        {
            _sessions[peerId] = session;
        }
        var local = conn.LocalEndPoint?.Address ?? IPAddress.Loopback;
        session.LocalLink = NetworkInventory.LinkTypeFor(local);
        session.PathKind = PathSelector.Classify(session.LocalLink, LocalLinkType.Other); // refined by the peer's hello
        EnsureLink(peerId).SessionStarted(conn.RemoteEndPoint, initiatedBySelf, session.LocalLink);
        conn.MessageReceived += (c, m) => _ = HandleMessageAsync(session, m);
        conn.Closed += (c, reason) => OnDisconnected(session, reason);
        RuntimeLog.Info($"connected {peerId[..8]} {(initiatedBySelf ? "out" : "in")} {conn.RemoteEndPoint}");
        _ = SendHelloAsync(session);
        Changed?.Invoke();
    }

    private void OnDisconnected(PeerSession session, string reason)
    {
        var peerId = session.Connection.RemoteDeviceId;
        if (!_sessions.TryRemove(new KeyValuePair<string, PeerSession>(peerId, session))) return; // replaced by a newer session
        RuntimeLog.Info($"disconnected {peerId[..8]} reason={reason}");
        EndPeer(peerId, reason);
        if (_links.TryGetValue(peerId, out var link)) link.SessionEnded(reason);
    }

    private void EndPeer(string peerId, string reason)
    {
        // Publisher side: drop every subscription of this peer.
        Subscriptions.RemoveSubscriber(peerId);
        List<Publication> pubs;
        lock (_gate)
        {
            pubs = _publications.Where(kv => kv.Key.Peer == peerId).Select(kv => kv.Value).ToList();
            foreach (var p in pubs) _publications.Remove((p.PeerId, p.Key));
        }
        foreach (var p in pubs) StopPublication(p);
        // Receiver side: inputs of this peer show "接続待ち" until reconnected (no frozen image).
        List<RemoteInput> inputs;
        lock (_gate) inputs = _remote.Values.Where(r => r.Input.DeviceId == peerId).ToList();
        foreach (var r in inputs) r.Detach(reason);
        _peerInputs.TryRemove(peerId, out _);
        _peerCamerasOff.TryRemove(peerId, out _);
        _peerRoles.TryRemove(peerId, out _);
        _programOffers.TryRemove(peerId, out _);
        Changed?.Invoke();
    }

    private async Task SendHelloAsync(PeerSession s)
    {
        try
        {
            var hello = new HelloBody(1, Profile.Name, Profile.Role.ToString(), s.LocalLink.ToString(), MediaEndPoint!.Port, AdvertisedInputs(), Profile.PtzPeers.Contains(s.Connection.RemoteDeviceId), ControlEndPoint?.Port ?? 0, CamerasOff(), OffersProgramTo(s.Connection.RemoteDeviceId));
            await s.Connection.SendAsync(ControlMessage.Create(MessageTypes.Hello, hello), _cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException or TransportProtocolException)
        {
            RuntimeLog.Warn($"hello failed: {RuntimeLog.Describe(ex)}");
        }
    }

    /// <summary>Only sources that pass the send policy are ever advertised. Received inputs never are.</summary>
    internal List<AdvertisedInput> AdvertisedInputs()
    {
        if (!SendsCameras || SendingStopped) return [];
        return Sources.Sources
            .Where(s => s.Usable && SendPolicy.Evaluate(s.Descriptor, Sources.TestGeneratorsAllowed).Allowed)
            .Select(s => new AdvertisedInput(s.Key, s.DisplayName, s.Descriptor.Origin.ToString(), s.Status.ToString(), 0, 0))
            .ToList();
    }

    /// <summary>Own cameras that could be sent but are not, so the other side can tell 配信オフ from a missing camera.</summary>
    private int CamerasOff()
    {
        if (!SendsCameras) return 0;
        return Sources.Sources.Count(s => s.Usable &&
            SendPolicy.Evaluate(s.Descriptor with { ExplicitlyAllowed = true }, Sources.TestGeneratorsAllowed).Allowed &&
            (SendingStopped || !s.Descriptor.ExplicitlyAllowed));
    }

    private void SetPeerInputs(string peerId, IReadOnlyList<AdvertisedInput>? inputs, int? camerasOff)
    {
        _peerInputs[peerId] = inputs ?? [];
        if (camerasOff is >= 0) _peerCamerasOff[peerId] = camerasOff.Value; else _peerCamerasOff.TryRemove(peerId, out _);
    }

    private void OnSourcesChanged()
    {
        // Policy re-check on enumeration: stop subscriptions of sources that became absent or unsendable.
        foreach (var s in Sources.Sources)
        {
            var d = Sources.Sendable(s.Key);
            if (d is null || !d.Allowed) EndInput(s.Key, d?.Reason ?? "absent");
        }
        _ = BroadcastInputsAsync();
        ApplySoon(); // a camera that came (back) is captured when it is used or viewed
        Changed?.Invoke();
    }

    private async Task BroadcastInputsAsync()
    {
        var (inputs, off) = (AdvertisedInputs(), CamerasOff());
        foreach (var s in _sessions.Values)
        {
            var body = new InputsBody(inputs, off, OffersProgramTo(s.Connection.RemoteDeviceId));
            try { await s.Connection.SendAsync(ControlMessage.Create(MessageTypes.Inputs, body), _cts.Token).ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException or TransportProtocolException) { }
        }
    }

    private async Task HandleMessageAsync(PeerSession s, ControlMessage m)
    {
        try
        {
            if (!ReferenceEquals(Session(s.Connection.RemoteDeviceId), s)) return;
            switch (m.Type)
            {
                case MessageTypes.Hello:
                    {
                        var h = m.GetBody<HelloBody>();
                        if (h is null) return;
                        s.RemoteMediaPort = h.MediaPort;
                        if (h.ControlPort is > 0 and <= 65535) LearnEndpoint(s.Connection.RemoteDeviceId, new IPEndPoint(s.Connection.RemoteEndPoint.Address, h.ControlPort));
                        // The hello carries the sender's local link type; with ours it gives the path kind (e.g. wired+Wi-Fi).
                        if (Enum.TryParse<LocalLinkType>(h.Link, out var remoteLink) && Enum.IsDefined(remoteLink)) s.PathKind = PathSelector.Classify(s.LocalLink, remoteLink);
                        if (SafeText(h.Name) is var told and not "-") Trust.UpdateDisplayName(s.Connection.RemoteDeviceId, told);
                        if (h.Role is not null) _peerRoles[s.Connection.RemoteDeviceId] = h.Role;
                        SetPeerInputs(s.Connection.RemoteDeviceId, h.Inputs, h.CamerasOff);
                        OnProgramOffer(s.Connection.RemoteDeviceId, h.Program == true);
                        Changed?.Invoke();
                        ResubscribePeer(s.Connection.RemoteDeviceId);
                        OnPeerInputs(s.Connection.RemoteDeviceId);
                        break;
                    }
                case MessageTypes.Inputs:
                    {
                        var b = m.GetBody<InputsBody>();
                        SetPeerInputs(s.Connection.RemoteDeviceId, b?.Inputs, b?.CamerasOff);
                        OnProgramOffer(s.Connection.RemoteDeviceId, b?.Program == true);
                        Changed?.Invoke();
                        ResubscribePeer(s.Connection.RemoteDeviceId);
                        OnPeerInputs(s.Connection.RemoteDeviceId);
                        break;
                    }
                case MessageTypes.Subscribe:
                    {
                        var b = m.GetBody<SubscribeBody>();
                        var result = b is null ? Fail("bad-request") : HandleSubscribe(s, b);
                        await s.Connection.SendAsync(ControlMessage.Reply(m, MessageTypes.SubscribeResult, result), _cts.Token).ConfigureAwait(false);
                        break;
                    }
                case MessageTypes.Unsubscribe:
                    {
                        var b = m.GetBody<UnsubscribeBody>();
                        if (b is not null) HandleUnsubscribe(s.Connection.RemoteDeviceId, b.Key, b.Generation);
                        break;
                    }
                case MessageTypes.SetQuality:
                    {
                        var b = m.GetBody<SetQualityBody>();
                        var ok = b is not null && HandleSetQuality(s.Connection.RemoteDeviceId, b);
                        await s.Connection.SendAsync(ControlMessage.Reply(m, MessageTypes.SetQualityResult, new SetQualityResultBody(ok, ok ? "ok" : "rejected")), _cts.Token).ConfigureAwait(false);
                        break;
                    }
                case MessageTypes.SubscriptionEnded:
                    {
                        var b = m.GetBody<SubscriptionEndedBody>();
                        if (b is null) return;
                        RemoteInput? r;
                        lock (_gate) _remote.TryGetValue(new InputRef(s.Connection.RemoteDeviceId, b.Key), out r);
                        if (r is not null && r.Generation == b.Generation) r.Detach(b.Reason);
                        break;
                    }
                case MessageTypes.Ptz:
                    var motionResult = MoveLocal(s, m.GetBody<PtzBody>());
                    await s.Connection.SendAsync(ControlMessage.Reply(m, MessageTypes.PtzResult, motionResult), _cts.Token).ConfigureAwait(false);
                    break;
                default:
                    // Unknown types are ignored; state notifications are never executed as commands.
                    break;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // A malformed body from a trusted peer must not escape: log the type only (no peer-supplied text).
            RuntimeLog.Warn($"message {SafeText(m.Type)} failed: {ex.GetType().Name}");
        }

        static SubscribeResultBody Fail(string reason) => new(false, reason, 0, 0, null, null, 0, 0, 0);
    }

    // ------------------------------------------------------------------ publisher side

    /// <summary>Camera keys are ours ("cam-…", "test-…"): short and from a fixed alphabet. Anything else is refused
    /// before it reaches lookups or logs.</summary>
    public static bool IsValidKey(string? key) =>
        key is { Length: > 0 and <= 64 } && key.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    public static string SafeText(string? text)
    {
        var t = new string((text ?? "").Where(c => !char.IsControl(c)).Take(64).ToArray());
        return t.Length == 0 ? "-" : t;
    }

    private SubscribeResultBody HandleSubscribe(PeerSession s, SubscribeBody b)
    {
        if (!IsValidKey(b.Key)) return new SubscribeResultBody(false, "bad-key", 0, 0, null, null, 0, 0, 0);
        var peerId = s.Connection.RemoteDeviceId;
        static SubscribeResultBody Fail(string reason) => new(false, reason, 0, 0, null, null, 0, 0, 0);
        if (b.Key == ProgramKey)
        {
            if (!HasProgram || _peerRoles.GetValueOrDefault(peerId) != nameof(NodeRole.Display) || !IsProgramPeer(peerId)) return Fail("not-permitted");
        }
        else if (!SendsCameras) return Fail("not-a-sender");
        if (SendingStopped) return Fail("sending-stopped");
        if (!QualityNames.IsKnown(b.Quality)) return Fail("unknown-quality");
        if (b.ReceiverMediaPort is <= 0 or > 65535) return Fail("bad-port");
        var permitted = Trust.TryGet(peerId, out var tp) && tp!.Permissions.HasFlag(PeerPermissions.ViewStreams);
        var res = Subscriptions.Subscribe(peerId, b.Key, b.Quality, SendableOf, permitted, DateTimeOffset.UtcNow);
        if (!res.Ok)
        {
            RuntimeLog.Info($"subscribe rejected peer={peerId[..8]} key={b.Key} reason={res.Reason}");
            return Fail(res.Reason);
        }
        var sub = res.Subscription!;
        var source = SourceOf(b.Key)!;
        var key = MediaKey.Generate((int)(sub.Generation & 0x7FFFFFFF));
        var receiverEp = new IPEndPoint(s.Connection.RemoteEndPoint.Address, b.ReceiverMediaPort);
        var sender = new MediaSender(_media!, receiverEp, key, new MediaSenderOptions());
        var pub = new Publication(peerId, b.Key, sub.Generation, sender, QualityProfile.ByName(b.Quality));
        Publication? old;
        lock (_gate)
        {
            // A stop, replacement or revocation can arrive during sender creation.
            if (SendingStopped || !ReferenceEquals(Session(peerId), s) || !Trust.Contains(peerId)
                || !Subscriptions.IsCurrent(peerId, b.Key, sub.Generation)
                || (b.Key == ProgramKey && !IsProgramPeer(peerId)) || source is null || SendableOf(b.Key)?.Allowed != true)
            {
                Subscriptions.Unsubscribe(peerId, b.Key, sub.Generation);
                sender.Dispose();
                return Fail("no-longer-available");
            }
            _publications.TryGetValue((peerId, b.Key), out old);
            _publications[(peerId, b.Key)] = pub;
            pub.Switched += (p, released) => ReleasePublisher(p, released);
            AttachToPublisher(pub, source);
        }
        if (old is not null) StopPublication(old);
        sender.KeyframeRequested += () =>
        {
            StreamPublisher? a, b;
            lock (pub.Sync) { a = pub.Publisher; b = pub.Pending; }
            // The pending publisher takes over on its first IDR. An extra large IDR at
            // the previous resolution would compete with the recovery frame.
            (b ?? a)?.RequestKeyframe();
        };
        sender.ReportReceived += r => OnReceiverReport(pub, r);
        RuntimeLog.Info($"subscribe ok peer={peerId[..8]} key={b.Key} q={b.Quality} gen={sub.Generation}");
        Changed?.Invoke();
        return new SubscribeResultBody(true, "ok", sub.Generation, key.Ssrc, key.Key16, key.Salt12, _media!.LocalEndPoint.Port, pub.Quality.Width, pub.Quality.Height);
    }

    /// <summary>Gets or creates the shared publisher for (source, quality) and attaches the publication's sink to it
    /// atomically, so a concurrent release can never dispose it in between.</summary>
    private StreamPublisher AcquirePublisher(Publication pub, QualityProfile q, LocalSource source, bool congestedStart = false)
    {
        lock (_gate)
        {
            var k = (pub.Key, q.Name);
            if (!_publishers.TryGetValue(k, out var publisher))
            {
                var key = pub.Key;
                publisher = new StreamPublisher(source, q, () => SendableOf(key) ?? SendDecision.Deny("absent"), _encoders, congestedStart, program: key == ProgramKey);
                _publishers[k] = publisher;
            }
            publisher.AddSink(pub.SinkFor(publisher));
            return publisher;
        }
    }

    private void AttachToPublisher(Publication pub, LocalSource source)
    {
        lock (_gate)
        {
            var publisher = AcquirePublisher(pub, pub.Quality, source);
            lock (pub.Sync) pub.Publisher = publisher;
        }
    }

    /// <summary>Detaches the publication's sink from <paramref name="p"/> unless the publication still uses it
    /// (as current or pending); disposes the publisher, off the caller's thread, when no sink is left.</summary>
    private void ReleasePublisher(Publication pub, StreamPublisher p)
    {
        StreamPublisher? toDispose = null;
        lock (_gate)
        {
            if (pub.References(p)) return;
            p.RemoveSink(pub.SinkId);
            if (p.SinkCount == 0 && _publishers.TryGetValue((p.SourceKey, p.Quality.Name), out var cur) && ReferenceEquals(cur, p))
            {
                _publishers.Remove((p.SourceKey, p.Quality.Name));
                toDispose = p;
            }
        }
        // Disposing joins the encode thread and closes the encoder: never on an encoder callback or socket thread.
        if (toDispose is not null) _ = Task.Run(toDispose.Dispose, CancellationToken.None);
    }

    private void DetachFromPublisher(Publication pub)
    {
        StreamPublisher? a, b;
        lock (_gate)
        {
            lock (pub.Sync)
            {
                a = pub.Publisher;
                b = pub.Pending;
                pub.Publisher = null;
                pub.Pending = null;
            }
        }
        if (a is not null) ReleasePublisher(pub, a);
        if (b is not null) ReleasePublisher(pub, b);
    }

    private bool HandleSetQuality(string peerId, SetQualityBody b)
    {
        if (!IsValidKey(b.Key)) return false;
        if (!QualityNames.IsKnown(b.Quality)) return false;
        Publication? pub;
        lock (_gate) _publications.TryGetValue((peerId, b.Key), out pub);
        if (pub is null || pub.Generation != b.Generation || !Subscriptions.IsCurrent(peerId, b.Key, b.Generation)) return false;
        var q = QualityProfile.ByName(b.Quality);
        var source = SourceOf(b.Key);
        if (source is null) return false;
        StreamPublisher? stale = null;
        lock (_gate)
        {
            if (SendingStopped || _publications.GetValueOrDefault((peerId, b.Key)) != pub) return false;
            lock (pub.Sync)
            {
                if (q == pub.Quality) return true;
                pub.Quality = q;
                if (pub.Publisher is { } cur && cur.Quality == q)
                {
                    stale = pub.Pending; // switched back before the pending one took over
                    pub.Pending = null;
                }
                else if (pub.Pending is not { } p || p.Quality != q)
                {
                    stale = pub.Pending;
                    pub.Pending = AcquirePublisher(pub, q, source, b.Drain); // AddSink requests an IDR
                    if (b.Drain && pub.Publisher is { } active && q.BitrateKbps < active.Quality.BitrateKbps)
                        pub.DrainForDownshift();
                }
            }
        }
        if (stale is not null) ReleasePublisher(pub, stale);
        return true;
    }

    private void HandleUnsubscribe(string peerId, string key, long generation)
    {
        if (!IsValidKey(key)) return;
        if (!Subscriptions.Unsubscribe(peerId, key, generation)) return;
        Publication? pub;
        lock (_gate)
        {
            if (_publications.TryGetValue((peerId, key), out pub) && pub.Generation == generation) _publications.Remove((peerId, key));
            else pub = null;
        }
        if (pub is not null) StopPublication(pub);
        Changed?.Invoke();
    }

    private void EndInput(string key, string reason)
    {
        Subscriptions.RemoveInput(key);
        List<Publication> pubs;
        lock (_gate)
        {
            pubs = _publications.Values.Where(p => p.Key == key).ToList();
            foreach (var p in pubs) _publications.Remove((p.PeerId, p.Key));
        }
        foreach (var p in pubs)
        {
            StopPublication(p);
            if (_sessions.TryGetValue(p.PeerId, out var s))
                _ = s.Connection.SendAsync(ControlMessage.Create(MessageTypes.SubscriptionEnded, new SubscriptionEndedBody(key, p.Generation, reason)), _cts.Token);
        }
    }

    private void StopPublication(Publication p)
    {
        DetachFromPublisher(p);
        p.Sender.Dispose();
    }

    /// <summary>
    /// Stateful loss-based control (hysteresis) per publication; the shared encoder follows the lowest target of
    /// its subscribers. Changes are quantised (15 % or more, at most every 1 s down / 4 s up) because some
    /// hardware encoders restart, and emit an IDR, on every bitrate change.
    /// </summary>
    private void OnReceiverReport(Publication pub, ReceiverReport report)
    {
        pub.ObserveLoss(report);
        pub.LastReport = report;
        StreamPublisher? publisher;
        var now = Stopwatch.GetElapsedTime(_started);
        int max;
        lock (pub.Sync)
        {
            publisher = pub.Publisher;
            if (publisher is null || pub.IgnorePreviousRate) return;
            max = publisher.BitrateCeiling;
            pub.Rate = BitrateController.Next(pub.Rate ?? BitrateState.Start(max), report, max, now);
        }
        var target = max;
        lock (_gate)
            foreach (var p in _publications.Values)
                if (p.RateFor(publisher) is { } rate) target = Math.Min(target, rate);
        var current = publisher.BitrateKbps;
        if (target == current) return;
        var change = Math.Abs(target - current) / (double)current;
        var since = now - pub.LastRateChange;
        var down = target < current;
        if ((down && (change >= 0.15 || target == BitrateController.MinKbps) && since >= TimeSpan.FromSeconds(1))
            || (!down && (change >= 0.15 || target == max) && since >= TimeSpan.FromSeconds(4)))
        {
            pub.LastRateChange = now;
            publisher.SetBitrate(target);
        }
    }

    /// <summary>Immediate stop of all sending (tray / UI). Takes priority over reconnection.</summary>
    public void StopAllSending()
    {
        SendingStopped = true;
        foreach (var s in Sources.Sources) EndInput(s.Key, "sending-stopped");
        EndInput(ProgramKey, "sending-stopped");
        _ = BroadcastInputsAsync();
        SaveSendingStopped();
        RuntimeLog.Info("all sending stopped by user");
        Changed?.Invoke();
    }

    public void ResumeSending()
    {
        SendingStopped = false;
        _ = BroadcastInputsAsync();
        SaveSendingStopped();
        Changed?.Invoke();
    }

    /// <summary>Stopping takes effect even if the next launch cannot inherit that choice.</summary>
    public bool SendingStateSaveFailed { get; private set; }

    private void SaveSendingStopped()
    {
        try
        {
            lock (_gate)
            {
                Profile = Profile with { SendingStopped = SendingStopped };
                Profile.Save(ProfilePath);
                SendingStateSaveFailed = false;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SendingStateSaveFailed = true;
            RuntimeLog.Warn($"sending state not saved: {RuntimeLog.Describe(ex)}");
        }
    }

    public void SetCameraAllowed(string key, bool allowed)
    {
        Sources.SetAllowed(key, allowed);
        if (CameraKeys.IsScreenKey(key)) return; // consent belongs to this picker session
        lock (_gate)
        {
            Profile = Profile with { AllowedCameraKeys = [.. Sources.AllowedKeys] };
            Profile.Save(ProfilePath);
        }
    }

    /// <summary>有効 of a camera of this PC. Off: it leaves the output, is sent to nobody and is not opened. 配信 is remembered.</summary>
    public void SetCameraEnabled(string key, bool enabled)
    {
        if (CameraKeys.IsScreenKey(key)) return;
        UpdateProfile(p => p with { DisabledCameraKeys = enabled ? [.. p.DisabledCameraKeys.Where(k => k != key)] : [.. p.DisabledCameraKeys.Append(key).Distinct()] });
        if (!enabled) Switcher?.TakeOut(i => i == LocalInput(key));
        Sources.SetEnabled(key, enabled); // ends the sending and releases the camera
    }

    public IReadOnlyList<PublicationView> Publications()
    {
        lock (_gate)
        {
            return _publishers.Values.Select(p =>
            {
                var e = p.EncodeTimes;
                var report = _publications.Values.Where(x => x.References(p)).Select(x => x.LastReport).FirstOrDefault(r => r is not null);
                return new PublicationView(p.SourceKey, p.Quality.Name, p.SinkCount, p.FramesEncoded, p.FramesDropped, p.FramesRefused,
                    p.Codec is { } c ? $"{c.Name}{(c.IsHardware ? " (HW)" : "")}" : null, e.P50, p.LastError,
                    p.BitrateKbps, report?.FractionLost ?? 0, (report?.ReceivedBitrateBps ?? 0) / 1000.0);
            }).ToList();
        }
    }

    // ------------------------------------------------------------------ receiver side

    /// <summary>Sets the inputs (local or remote) this receiver uses. Remote ones are subscribed; local ones captured.</summary>
    public void SetWanted(IEnumerable<InputRef> inputs)
    {
        lock (_gate)
        {
            _wanted.Clear();
            foreach (var i in inputs) if (i.DeviceId != Identity.DeviceId || Sources.Find(i.CameraKey) is not null) _wanted.Add(i);
        }
        ApplyWanted();
    }

    public IReadOnlyCollection<InputRef> Wanted
    {
        get { lock (_gate) return [.. _wanted]; }
    }

    private HashSet<InputRef> _sceneInputs = [];

    /// <summary>Inputs the program, the preview or a running transition refer to: these are always received.</summary>
    public static HashSet<InputRef> SceneInputs(SwitcherSnapshot snap)
    {
        ArgumentNullException.ThrowIfNull(snap);
        var set = new HashSet<InputRef>(snap.Program.Inputs);
        set.UnionWith(snap.Preview.Inputs);
        set.UnionWith(snap.Recovering);
        if (snap.TransitionTarget is { } t) set.UnionWith(t.Inputs);
        return set;
    }

    /// <summary>Inputs actually received/captured now: the explicit selection plus every scene input.</summary>
    public IReadOnlyCollection<InputRef> ActiveInputs
    {
        get { lock (_gate) return [.. _wanted.Union(_sceneInputs)]; }
    }

    /// <summary>True when the input is on program or in a running transition (protected from unticking).</summary>
    public bool IsOnAir(InputRef input)
    {
        if (Switcher?.Snapshot() is not { } s) return false;
        return s.Program.Inputs.Contains(input) || (s.TransitionTarget?.Inputs.Contains(input) ?? false);
    }

    public InputRef LocalInput(string key) => new(Identity.DeviceId, key);

    private readonly object _applyGate = new();

    /// <summary>
    /// Brings captures, feeds and subscriptions in line with the explicit selection plus the scene inputs.
    /// Serialized: two concurrent passes (e.g. a scene change dropping a local input while the next one re-adds
    /// it) could otherwise release a capture right after the other pass re-acquired it, leaving the input
    /// wanted but never fed again.
    /// </summary>
    private void ApplyWanted()
    {
        lock (_applyGate) ApplyWantedCore();
        ReplanQuality();
        Changed?.Invoke();
    }

    private void ApplyWantedCore()
    {
        if (_stopping) return;
        HashSet<InputRef> wanted;
        lock (_gate) wanted = [.. _wanted.Union(_sceneInputs)];
        wanted.UnionWith(ViewedInputs());
        // Whatever refers to them (a recalled scene too): a disabled camera is not opened, a PC with 映像を受信 off is not asked.
        wanted.RemoveWhere(i => i.DeviceId == Identity.DeviceId ? Sources.Find(i.CameraKey) is not { Enabled: true } : !IsBrowser(i) && !MayAsk(i));
        // Local inputs: one capture shared with sending (提案3).
        foreach (var w in wanted.Where(w => w.DeviceId == Identity.DeviceId))
        {
            var src = Sources.Find(w.CameraKey);
            if (src is null) continue;
            lock (_gate)
            {
                if (_localLeases.ContainsKey(w.CameraKey)) continue;
                try { _localLeases[w.CameraKey] = src.Acquire(); }
                catch (NativeMediaException ex) { RuntimeLog.Error($"local input {w.CameraKey}", ex); continue; }
            }
            Composition?.RegisterFeed(w, src);
        }
        foreach (var key in _localLeases.Keys.ToList())
        {
            var r = LocalInput(key);
            if (wanted.Contains(r)) continue;
            lock (_gate)
            {
                if (_localLeases.Remove(key, out var lease)) lease.Dispose();
            }
            Composition?.UnregisterFeed(r);
        }
        if (Composition is null) return; // sender only: nothing is received
        // Remote inputs. Browser cameras come to us by themselves and register their own feed.
        foreach (var w in wanted.Where(w => w.DeviceId != Identity.DeviceId && !IsBrowser(w)))
        {
            RemoteInput r;
            lock (_gate)
            {
                if (!_remote.TryGetValue(w, out r!))
                {
                    r = new RemoteInput(this, w);
                    _remote[w] = r;
                }
            }
            Composition.RegisterFeed(w, r.Feed);
            if (!Trust.TryGet(w.DeviceId, out _)) continue;
            EnsureLink(w.DeviceId);
            _ = r.EnsureSubscribedAsync();
        }
        List<RemoteInput> drop;
        lock (_gate)
        {
            drop = _remote.Values.Where(r => !wanted.Contains(r.Input)).ToList();
            foreach (var d in drop) _remote.Remove(d.Input);
        }
        foreach (var d in drop)
        {
            Composition.UnregisterFeed(d.Input);
            _ = d.CloseAsync();
        }
    }

    private void ResubscribePeer(string peerId)
    {
        List<RemoteInput> list;
        lock (_gate) list = _remote.Values.Where(r => r.Input.DeviceId == peerId).ToList();
        foreach (var r in list) _ = r.EnsureSubscribedAsync();
    }

    private readonly Dictionary<string, PathEstimator> _paths = [];
    private readonly RenderPressure _pressure = new(Environment.ProcessorCount);
    private readonly SystemCpu _cpu = new();
    internal QualityProfile ReceiveCeiling
    {
        get
        {
            var configured = QualityProfile.ByName(Profile.DefaultQuality);
            var ceiling = _pressure.Ceiling;
            return configured.BitrateKbps <= ceiling.BitrateKbps ? configured : ceiling;
        }
    }
    private long _lastMissed, _lastOverflow, _lastSlow;
    private readonly long _started = Stopwatch.GetTimestamp();

    /// <summary>Per peer: raw loss and received rate over the last interval feed a <see cref="PathEstimator"/>.</summary>
    private void UpdatePathEstimates(List<RemoteInput> remote, TimeSpan elapsed)
    {
        var missed = Composition?.MissedTicks ?? 0;
        var overflow = remote.Sum(r => r.Feed.QueueOverflows);
        var missedNow = missed - _lastMissed;
        // Idle time, a stalled stream and a saturated renderer are not proof that the
        // next level is sustainable. Only count live, timely frames toward recovery.
        var cpuSaturated = _cpu.Sample() >= 95;
        if (Composition is { } engine) engine.CpuSaturated = cpuSaturated;
        var renderLate = Composition is { HasHeadroom: false } && remote.Any(r => r.Feed.LastFrameTimestamp != 0);
        var healthy = !renderLate && remote.Count > 0 &&
            remote.All(r =>
            {
                var last = r.Feed.LastFrameTimestamp;
                return last > 0 && Stopwatch.GetElapsedTime(last) < TimeSpan.FromMilliseconds(250);
            });
        var slowTicks = Composition?.SlowTicks ?? 0;
        var changed = _pressure.Sample(elapsed, missedNow, overflow - _lastOverflow, healthy, cpuSaturated, renderLate,
            renderLate ? slowTicks - _lastSlow : 0);
        _lastSlow = slowTicks;
        (_lastMissed, _lastOverflow) = (missed, overflow);
        if (changed) RuntimeLog.Info($"render pressure ceiling={_pressure.Ceiling.Name}");
        var sampleTime = Stopwatch.GetElapsedTime(_started);
        HashSet<string>? congested = null;
        foreach (var g in remote.GroupBy(r => r.Input.DeviceId))
        {
            double bytes = 0, packets = 0, lost = 0, unrecovered = 0, dropped = 0;
            var slow = false;
            var early = false;
            foreach (var r in g)
            {
                if (r.ReceiverStats is not { } st) continue;
                var prev = r.LastSample;
                var delayed = r.Transit.Sample();
                early |= r.ConsumeSlowTrain();
                r.LastSample = (r.Generation, st.BytesReceived, st.PacketsReceived, st.PacketsLost, st.PacketsUnrecovered, st.FramesDropped);
                if (r.Traffic.Resumed(st.PacketsReceived > prev.Packets, sampleTime)) continue;
                if (prev.Generation != r.Generation || st.BytesReceived < prev.Bytes) continue;
                slow |= delayed;
                bytes += st.BytesReceived - prev.Bytes;
                packets += st.PacketsReceived - prev.Packets;
                lost += st.PacketsLost - prev.Lost;
                unrecovered += Math.Max(0, st.PacketsUnrecovered - prev.Unrecovered);
                dropped += Math.Max(0, st.FramesDropped - prev.Dropped);
            }
            if (packets + lost <= 0) continue;
            PathEstimator est;
            lock (_gate)
            {
                if (!_paths.TryGetValue(g.Key, out est!))
                    _paths[g.Key] = est = new PathEstimator(Random.Shared.Next(5001));
            }
            var kbps = bytes * 8 / 1000 / elapsed.TotalSeconds;
            if (_links.TryGetValue(g.Key, out var link)) link.ReportLoss(lost / (packets + lost));
            // Falling behind on the local render clock is not evidence of a congested path.
            var queueGrowing = early || (slow && missedNow == 0 && (!cpuSaturated && !renderLate || lost > 0));
            // The first short window can contain pre-congestion bytes. Leave room
            // for two recovery streams and their keyframes until the path settles.
            var estimate = early ? Math.Min(kbps, QualityProfile.P720.BitrateKbps * 0.8) : kbps;
            if (est.Update(elapsed, estimate, lost / (packets + lost), Profile.ReceiveBudgetKbps, unrecovered >= 3 && dropped >= 2, queueGrowing, early))
            {
                RuntimeLog.Info($"path {g.Key[..8]} cap={(est.CapKbps is { } c ? $"{c}kbps" : "none")} (received {kbps:0}kbps, loss {lost / (packets + lost):P1}, early={early})");
                changed = true;
                if (early) (congested ??= []).Add(g.Key);
            }
        }
        if (changed) ReplanQuality(urgent: true, congested);
    }

    public void ReplanQuality() => ReplanQuality(urgent: false);

    private void ReplanQuality(bool urgent, HashSet<string>? congested = null)
    {
        if (Switcher is null) return;
        var snap = Switcher.Snapshot();
        var requests = new List<QualityRequest>();
        List<RemoteInput> remote;
        lock (_gate) remote = [.. _remote.Values];
        var program = snap.Program.Inputs.Concat(snap.TransitionTarget?.Inputs ?? []).ToHashSet();
        var preview = snap.Preview.Inputs.ToHashSet();
        foreach (var r in remote)
            requests.Add(new QualityRequest(r.Input, program.Contains(r.Input) ? InputUse.Program : preview.Contains(r.Input) ? InputUse.Preview : InputUse.Thumbnail));
        var max = ReceiveCeiling;
        var plan = QualityPlanner.Plan(requests, Profile.ReceiveBudgetKbps, max).ToDictionary();
        var configured = QualityProfile.ByName(Profile.DefaultQuality);
        var unloaded = max == configured ? plan : QualityPlanner.Plan(requests, Profile.ReceiveBudgetKbps, configured).ToDictionary();
        var reasons = plan.Where(kv => kv.Value.BitrateKbps < unloaded[kv.Key].BitrateKbps).ToDictionary(kv => kv.Key, _ => "このPCの負荷");
        // A congested peer path gets its own, smaller budget; each input takes the lower of the two plans.
        List<(string Peer, int Cap)> caps;
        lock (_gate) caps = [.. _paths.Where(kv => kv.Value.CapKbps is not null).Select(kv => (kv.Key, kv.Value.CapKbps!.Value))];
        foreach (var (peer, cap) in caps)
        {
            var peerPlan = QualityPlanner.Plan([.. requests.Where(q => q.Input.DeviceId == peer)], cap, max);
            foreach (var (input, q) in peerPlan)
                if (plan.TryGetValue(input, out var g) && q.BitrateKbps < g.BitrateKbps) (plan[input], reasons[input]) = (q, "回線の混雑");
        }
        foreach (var r in remote)
            if (plan.TryGetValue(r.Input, out var q))
            {
                r.Limit = reasons.GetValueOrDefault(r.Input);
                r.SetDesiredQuality(q, urgent, congested?.Contains(r.Input.DeviceId) == true);
            }
    }

    public IReadOnlyList<RemoteInputView> RemoteInputs()
    {
        List<RemoteInput> list;
        lock (_gate) list = [.. _remote.Values];
        return list.Select(r => r.View()).ToList();
    }

    internal PeerSession? Session(string deviceId) => _sessions.TryGetValue(deviceId, out var s) && !s.Connection.IsClosed ? s : null;
    internal MediaSocket MediaSocket => _media!;
    internal CancellationToken Stopping => _cts.Token;
    internal string NameOf(InputRef i) => _peerInputs.GetValueOrDefault(i.DeviceId)?.FirstOrDefault(a => a.Key == i.CameraKey)?.Name ?? i.CameraKey;
    internal bool PeerAdvertises(InputRef i) => i.CameraKey == ProgramKey ? IsDisplay && _programOffers.GetValueOrDefault(i.DeviceId) : _peerInputs.GetValueOrDefault(i.DeviceId)?.Any(a => a.Key == i.CameraKey) ?? false;

    private int _resumePending;
    public void NotifyResume() => Interlocked.Exchange(ref _resumePending, 1);

    private async Task HousekeepingLoop(CancellationToken ct)
    {
        var lastEnum = Stopwatch.GetTimestamp();
        var sampled = lastEnum;
        var watched = lastEnum;
        while (!ct.IsCancellationRequested)
        {
            try { await _congestion.WaitAsync(250, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
            // Camera hot-plug is also detected natively; periodic re-enumeration catches new devices.
            var resumed = Interlocked.Exchange(ref _resumePending, 0) != 0;
            if (OpensCameras && (resumed || Stopwatch.GetElapsedTime(lastEnum) > TimeSpan.FromSeconds(5)))
            {
                lastEnum = Stopwatch.GetTimestamp();
                if (IsAnyViewed) ApplySoon(); // a camera that could not be opened (busy, starting) is tried again
                try { Sources.RefreshCameras(); } catch (Exception ex) when (ex is not OutOfMemoryException) { RuntimeLog.Error("enumerate", ex); }
            }
            try
            {
                List<RemoteInput> remote;
                lock (_gate) remote = [.. _remote.Values];
                var now = Stopwatch.GetTimestamp();
                if (resumed)
                {
                    // Do not interpret time asleep as an outage or repeat a subscription.
                    lock (_gate) _paths.Clear();
                    foreach (var input in remote) input.RefreshAfterResume(now);
                    sampled = watched = now;
                    continue;
                }
                // Coalesce simultaneous hints without skewing the rate estimate.
                if (Stopwatch.GetElapsedTime(sampled, now).TotalMilliseconds < 25)
                {
                    await Task.Delay(25, ct).ConfigureAwait(false);
                    now = Stopwatch.GetTimestamp();
                }
                UpdatePathEstimates(remote, Stopwatch.GetElapsedTime(sampled, now));
                sampled = now;
                if (Stopwatch.GetElapsedTime(watched, now) < TimeSpan.FromSeconds(1)) continue;
                watched = now;
                foreach (var peer in remote.GroupBy(r => r.Input.DeviceId))
                {
                    if (Session(peer.Key) is { } active && peer.All(r => r.MediaStalled) &&
                        _links.TryGetValue(peer.Key, out var route) && route.TryMediaFailover())
                    {
                        _ = active.Connection.DisposeAsync().AsTask();
                        continue;
                    }
                    foreach (var r in peer) r.Watchdog();
                }
                foreach (var (peerId, link) in _links)
                    if (Session(peerId) is { } session) link.ReportRtt(session.Connection.LastRtt);
                BrokerTick();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // One bad iteration must never stop watchdogs and rate control for the rest of the process lifetime.
                RuntimeLog.Error("housekeeping", ex);
            }
        }
    }

    private readonly ConcurrentDictionary<string, IPEndPoint> _known = new();

    private string KnownEndpointsPath => Path.Combine(DataDirectory, "known-endpoints.json");

    /// <summary>
    /// Remembers where a trusted peer's control listener was reachable (its own announced port on the address it
    /// connected from) so either side can re-establish the connection after a restart. Only for trusted peers;
    /// test profiles keep loopback only.
    /// </summary>
    private void LearnEndpoint(string deviceId, IPEndPoint ep)
    {
        if (!Trust.TryGet(deviceId, out _)) return;
        if (Profile.TestProfile && !IPAddress.IsLoopback(ep.Address)) return;
        EnsureLink(deviceId).AddEndpoint(ep, EndpointSource.Learned);
        if (_known.TryGetValue(deviceId, out var cur) && cur.Equals(ep)) return;
        _known[deviceId] = ep;
        try
        {
            AtomicFile.WriteAllText(KnownEndpointsPath, System.Text.Json.JsonSerializer.Serialize(_known.ToDictionary(k => k.Key, k => k.Value.ToString())));
        }
        catch (IOException ex)
        {
            RuntimeLog.Warn($"known endpoints not saved: {RuntimeLog.Describe(ex)}");
        }
    }

    private List<(string Id, IPEndPoint Ep)> LoadKnownEndpoints()
    {
        try
        {
            if (!File.Exists(KnownEndpointsPath)) return [];
            var d = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(KnownEndpointsPath)) ?? [];
            var list = new List<(string, IPEndPoint)>();
            foreach (var (id, text) in d)
                if (IPEndPoint.TryParse(text, out var ep) && ep.Port > 0 && (!Profile.TestProfile || IPAddress.IsLoopback(ep.Address)))
                {
                    _known[id] = ep;
                    list.Add((id, ep));
                }
            return list;
        }
        catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException)
        {
            return [];
        }
    }

    private VirtualCameraRegistration? _vcam;

    /// <summary>Null when not registered (COM server missing) or not applicable.</summary>
    public string? VirtualCameraStatus { get; private set; }

    /// <summary>
    /// Creates the session-lifetime Frame Server camera "LanCamera" when this node writes the real output
    /// channel and the COM source is registered machine-wide. Test profiles never register a camera.
    /// </summary>
    private void StartVirtualCamera()
    {
        if (Profile.TestProfile || !Profile.RegisterVirtualCamera || Profile.OutputChannel != "LanCamera") return;
        try
        {
            if (!VirtualCameraRegistration.SourceRegistered)
            {
                VirtualCameraStatus = "not-registered";
                return;
            }
            _vcam = VirtualCameraRegistration.Create("LanCamera", systemLifetime: false);
            VirtualCameraStatus = "active";
        }
        catch (NativeMediaException ex)
        {
            VirtualCameraStatus = "error";
            RuntimeLog.Warn($"virtual camera: {RuntimeLog.Describe(ex)}");
        }
    }

    public async ValueTask DisposeAsync()
    {
        _screenInput?.Dispose();
        SaveOutput();
        _saveTimer?.Dispose();
        _stopping = true;
        _cts.Cancel();
        lock (_applyGate) { } // a pass that already started finishes before inputs are released
        _vcam?.Dispose();
        if (_housekeeping is not null) { try { await _housekeeping.ConfigureAwait(false); } catch (OperationCanceledException) { } }
        StopDiscovery();
        await StopBrokerAsync().ConfigureAwait(false);
        foreach (var l in _links.Values) l.Dispose();
        _links.Clear();
        List<RemoteInput> remote;
        lock (_gate) remote = [.. _remote.Values];
        foreach (var r in remote) await r.CloseAsync().ConfigureAwait(false);
        foreach (var s in _sessions.Values) await s.Connection.DisposeAsync().ConfigureAwait(false);
        _sessions.Clear();
        List<Publication> pubs;
        lock (_gate)
        {
            pubs = [.. _publications.Values];
            _publications.Clear();
        }
        foreach (var p in pubs) StopPublication(p);
        Composition?.Dispose();
        _program?.Dispose();
        List<BrowserInput> browsers;
        lock (_gate)
        {
            browsers = [.. _browserInputs.Values];
            _browserInputs.Clear();
        }
        foreach (var b in browsers) b.Dispose();
        lock (_gate)
        {
            foreach (var l in _localLeases.Values) l.Dispose();
            _localLeases.Clear();
        }
        if (_listener is not null) await _listener.DisposeAsync().ConfigureAwait(false);
        Relay?.Dispose();
        _media?.Dispose();
        _encoders.Dispose();
        Sources.Dispose();
        Identity.Dispose();
        _congestion.Dispose();
        _cts.Dispose();
        RuntimeLog.Info("node stopped");
    }
}
