using LanCamera.Core;
using LanCamera.Runtime.Media;
using LanCamera.Runtime.Native;

namespace LanCamera.Runtime.Net;

public enum InputKind
{
    Own,
    Pc,
    Browser,
}

/// <summary>One input as listed on the desktop and on the controller page.</summary>
public sealed record InputListItem(InputRef Input, InputKind Kind, string Device, string Camera, string State)
{
    /// <summary>端末名 デバイス名; a browser that did not tell its camera has only the first.</summary>
    public string ShortName => Camera.Length == 0 ? Device : $"{Device} {Camera}";
    public string Name => ShortName + Kind switch { InputKind.Own => "（この端末）", InputKind.Browser => "（ブラウザー）", _ => "" };
}

public sealed record BrowserInputView(InputRef Input, string Name, string Camera, bool Connected, bool Receiving, long Frames, double DecodeP50Ms, long Refused);

/// <summary>
/// v0.1.0: viewing (tiles and controller pages), automatic use of arriving cameras, the saved output, and cameras
/// of registered browsers.
/// </summary>
public sealed partial class LanCameraNode
{
    /// <summary>Received inputs shown only for viewing; the compositor has 31 slots in total.</summary>
    private const int MaxViewed = 16;
    public const int MaxBrowserCameras = 8;
    private const int MaxKnown = 512;
    private const string BrowserDevice = "browser-";

    private readonly Dictionary<InputRef, BrowserInput> _browserInputs = [];
    private long _browserDisconnectOrder;
    private bool _browserLimitHit;
    private readonly HashSet<InputRef> _knownInputs = [];
    private readonly object _saveGate = new();
    private Timer? _saveTimer;
    private string _savedOutput = "";
    private int _viewers;
    private readonly Dictionary<InputRef, int> _viewedAlone = []; // under _gate

    // ------------------------------------------------------------------ viewing

    /// <summary>Someone looks at the tiles (this PC's window, a controller page): own cameras are captured and the
    /// cameras of connected PCs received at low quality until the lease is disposed.</summary>
    public IDisposable BeginViewing()
    {
        Interlocked.Increment(ref _viewers);
        ApplySoon();
        return new ViewLease(this);
    }

    /// <summary>The same for a single input, which is all that is captured or received then.</summary>
    public IDisposable BeginViewing(InputRef input)
    {
        lock (_gate) _viewedAlone[input] = _viewedAlone.GetValueOrDefault(input) + 1;
        ApplySoon();
        return new ViewLease(this, input);
    }

    private bool IsAnyViewed { get { lock (_gate) return IsViewed || _viewedAlone.Count > 0; } }

    public bool IsViewed => Volatile.Read(ref _viewers) > 0;

    private sealed class ViewLease(LanCameraNode owner, InputRef? input = null) : IDisposable
    {
        private int _done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) != 0) return;
            if (input is not { } one) Interlocked.Decrement(ref owner._viewers);
            else
                lock (owner._gate)
                    if (--owner._viewedAlone[one] == 0) owner._viewedAlone.Remove(one);
            owner.ApplySoon();
        }
    }

    /// <summary>Off the caller's thread: opening or closing a camera can take a moment (UI and render threads must not wait).</summary>
    private void ApplySoon()
    {
        if (_stopping) return;
        _ = Task.Run(() =>
        {
            try { ApplyWanted(); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { RuntimeLog.Error("apply inputs", ex); }
        });
    }

    private IEnumerable<InputRef> ViewedInputs()
    {
        HashSet<InputRef> alone;
        lock (_gate) alone = [.. _viewedAlone.Keys];
        if (!IsViewed && alone.Count == 0) return [];
        var own = Sources.Sources.Where(s => s.Usable).Select(s => LocalInput(s.Key));
        if (IsViewed) return Composition is null ? own : own.Concat(ArrivedInputs().Take(MaxViewed)).Concat(ArrivedInputs().Where(alone.Contains));
        return (Composition is null ? own : own.Concat(ArrivedInputs())).Where(alone.Contains);
    }

    private IEnumerable<InputRef> ArrivedInputs() =>
        _peerInputs.Where(p => IsReceiving(p.Key)).SelectMany(p => p.Value.Where(a => IsValidKey(a.Key)).Select(a => new InputRef(p.Key, a.Key)));

    /// <summary>Latest picture of any input, for viewing (caller disposes). <paramref name="frameCount"/> identifies the picture.</summary>
    public VideoFrame? AcquireView(InputRef input, long after, out long frameCount)
    {
        var feed = FeedOf(input);
        frameCount = feed?.FrameCount ?? 0;
        if (feed is null || frameCount == after || feed.LastFrameTimestamp == 0) return null;
        // An input that stopped delivering has no current picture.
        return CompositionEngine.Fresh(feed, TimeSpan.FromSeconds(1)) ? feed.AcquireLatest() : null;
    }

    private IFrameFeed? FeedOf(InputRef input)
    {
        if (input.DeviceId == Identity.DeviceId) return Sources.Find(input.CameraKey);
        lock (_gate)
        {
            if (_browserInputs.TryGetValue(input, out var b)) return b.Feed;
            return _remote.TryGetValue(input, out var r) ? r.Feed : null;
        }
    }

    /// <summary>Own cameras, cameras offered by other PCs, browser cameras, and used inputs that are away now.</summary>
    public IReadOnlyList<InputListItem> Inputs()
    {
        var list = new List<InputListItem>();
        foreach (var s in Sources.Sources.Where(s => s.Usable))
            list.Add(new(LocalInput(s.Key), InputKind.Own, Profile.Name, s.DisplayName, LocalSourceStatusText.Ja(s.Status)));
        var remote = RemoteInputs().ToDictionary(v => v.Input);
        var peers = Peers();
        foreach (var p in peers)
            foreach (var a in p.Inputs.Where(a => IsValidKey(a.Key)).DistinctBy(a => a.Key))
            {
                var r = new InputRef(p.DeviceId, a.Key);
                list.Add(new(r, InputKind.Pc, p.Name, SafeText(a.Name), !p.Receiving && Composition is not null ? InputText.NotReceiving : remote.TryGetValue(r, out var v) ? InputText.Received(v.State) : p.Connected ? "未受信" : InputText.Away(false, null)));
            }
        foreach (var b in BrowserInputs().Where(b => b.Connected))
            list.Add(new(b.Input, InputKind.Browser, b.Name, b.Camera, b.Receiving ? "受信中" : "開始中"));
        RememberNames(list);
        var listed = list.Select(i => i.Input).ToHashSet();
        foreach (var i in Switcher?.Snapshot().Preview.Inputs ?? [])
        {
            if (!listed.Add(i) || (i.DeviceId == Identity.DeviceId && Sources.Find(i.CameraKey) is { Enabled: false })) continue;
            var kind = i.DeviceId == Identity.DeviceId ? InputKind.Own : IsBrowser(i) ? InputKind.Browser : InputKind.Pc;
            var peer = kind == InputKind.Pc ? peers.FirstOrDefault(p => p.DeviceId == i.DeviceId) : null;
            var (device, camera) = AwayName(i, kind);
            list.Add(new(i, kind, device, camera, kind == InputKind.Own ? "カメラが外れています" : InputText.Away(peer?.Connected == true, peer?.CamerasOff)));
        }
        var places = Profile.InputOrder.Select((id, n) => (id, n)).DistinctBy(x => x.id).ToDictionary(x => x.id, x => x.n, StringComparer.Ordinal);
        List<InputListItem> ordered = [.. list.OrderBy(i => places.GetValueOrDefault(i.Input.ToString(), int.MaxValue))]; // keeps the order of the others
        // The used ones stand in the order of their numbers, among the places they have.
        var used = Switcher?.Snapshot().Preview.Inputs.ToList() ?? [];
        var numbered = new Queue<InputListItem>(ordered.Where(i => used.Contains(i.Input)).OrderBy(i => used.IndexOf(i.Input)));
        return [.. ordered.Select(i => used.Contains(i.Input) ? numbered.Dequeue() : i)];
    }

    /// <summary>What a scene saved now is called until it is renamed; null while nothing is used.</summary>
    public string? NewSceneName()
    {
        if (Switcher is null || IsDisplay || Switcher.Snapshot().Preview is not { Layers.Count: > 0 } preview) return null;
        var inputs = Inputs();
        var cameras = string.Join("＋", preview.Inputs.Select(i => inputs.FirstOrDefault(x => x.Input == i)?.ShortName ?? "カメラ"));
        var layout = Layouts.Choices.FirstOrDefault(c => c.Kind == preview.Layout).Label ?? "自由";
        return preview.Layout == LayoutKind.Single ? cameras : $"{layout}　{cameras}";
    }

    /// <summary>A saved scene gets another name; what it shows stays.</summary>
    public bool RenameScene(string id, string name)
    {
        if (Scenes.Find(id) is not { } scene || SafeText(name?.Trim()) is not (var clean and not "-")) return false;
        if (clean != scene.Name) Scenes.Upsert(scene with { Name = clean });
        return true;
    }

    private readonly Dictionary<InputRef, (string Device, string Camera)> _names = [];

    private void RememberNames(IReadOnlyList<InputListItem> present)
    {
        var changed = false;
        lock (_gate)
            foreach (var i in present)
            {
                var had = _names.TryGetValue(i.Input, out var old);
                if (had && (old == (i.Device, i.Camera) || (i.Camera.Length == 0 && old.Device == i.Device))) continue; // a browser tells its camera a little later
                if (!had && _names.Count >= MaxOrder)
                {
                    if (_names.Keys.FirstOrDefault(k => present.All(p => p.Input != k)) is not { DeviceId: not null } away) continue;
                    _names.Remove(away);
                }
                _names[i.Input] = (i.Device, i.Camera);
                changed = true;
            }
        if (changed) SaveOutputSoon();
    }

    private const int MaxOrder = 64;
    private readonly object _orderGate = new();

    /// <summary>Puts a camera in front of another one in all lists (null: at the end). A used one also changes its place in
    /// the output, so that numbers and pictures follow the list; moving an unused one leaves the output alone.</summary>
    public bool MoveInput(InputRef moved, InputRef? before)
    {
        List<InputRef> order;
        lock (_orderGate)
        {
            var shown = Inputs().Select(i => i.Input).ToList();
            if (!shown.Contains(moved) || (before is { } b && !shown.Contains(b))) return false;
            if (before == moved) return true;
            order = [.. Profile.InputOrder.Select(s => InputRef.TryParse(s, out var r) ? r : (InputRef?)null).OfType<InputRef>().Distinct()];
            order.AddRange(shown.Except(order).ToList());
            // As shown now: numbers may have changed places since the order was saved.
            var asShown = new Queue<InputRef>(shown);
            order = [.. order.Select(i => shown.Contains(i) ? asShown.Dequeue() : i)];
            order.Remove(moved);
            order.Insert(before is { } next ? order.IndexOf(next) : order.Count, moved);
            for (var n = 0; order.Count > MaxOrder && n < order.Count;) // cameras that are away give way
                if (shown.Contains(order[n])) n++; else order.RemoveAt(n);
            UpdateProfile(p => p with { InputOrder = [.. order.Select(i => i.ToString())] });
        }
        if (Switcher?.Snapshot().Preview.Inputs.Contains(moved) == true)
            Switcher.Execute(new ReorderInputsCommand("order-" + Guid.NewGuid().ToString("N"), CommandSource.Api, order));
        Changed?.Invoke();
        return true;
    }

    private (string Device, string Camera) AwayName(InputRef i, InputKind kind)
    {
        lock (_gate)
            if (_browserInputs.TryGetValue(i, out var b) && (b.Camera.Length > 0 || !_names.ContainsKey(i))) return (b.Name, b.Camera);
        (string Device, string Camera) last;
        lock (_gate) last = _names.GetValueOrDefault(i, ("カメラ", kind == InputKind.Browser ? "" : "カメラ"));
        return kind switch
        {
            InputKind.Own => (Profile.Name, last.Camera),
            InputKind.Browser => last,
            _ => (Trust.TryGet(i.DeviceId, out var p) ? p!.DisplayName : "不明な端末", last.Camera),
        };
    }

    // ------------------------------------------------------------------ automatic use

    /// <summary>The other side offered these inputs. A camera seen for the first time goes to the output when there is
    /// room; one the user took out does not come back by itself.</summary>
    private void OnArrived(IReadOnlyCollection<InputRef> inputs, bool mayGoOnAir = true)
    {
        if (Switcher is null || inputs.Count == 0) return;
        List<InputRef> fresh;
        if (!mayGoOnAir) return; // stays new: it goes on air by itself once its person is allowed to control
        lock (_gate) fresh = [.. inputs.Where(i => _knownInputs.Count < MaxKnown && _knownInputs.Add(i))];
        if (fresh.Count == 0) return;
        if (Profile.AutoUseReceived)
            foreach (var i in fresh)
                Switcher.Execute(new UseInputCommand("auto-" + Guid.NewGuid().ToString("N"), CommandSource.Api, i, true, Auto: true));
        SaveOutputSoon();
    }

    public bool IsReceiving(string peerId) => Profile.ReceivePeers?.Contains(peerId) == true;

    /// <summary>映像を受信 for one PC. Off: nothing is asked of it, not even for the tiles, and its cameras leave the output.</summary>
    public void SetReceiving(string peerId, bool on)
    {
        if (!Trust.TryGet(peerId, out _) || IsReceiving(peerId) == on) return;
        UpdateProfile(p => p with { ReceivePeers = on ? [.. p.ReceivePeers ?? [], peerId] : [.. (p.ReceivePeers ?? []).Where(id => id != peerId)] });
        if (on) OnPeerInputs(peerId); else Switcher?.TakeOut(i => i.DeviceId == peerId);
        ApplySoon();
    }

    private void OnPeerInputs(string peerId)
    {
        if (IsDisplay || !IsReceiving(peerId)) return; // not seen yet: 自動で使用 applies when the receiving is switched on
        OnArrived([.. (_peerInputs.GetValueOrDefault(peerId) ?? []).Where(a => IsValidKey(a.Key)).Select(a => new InputRef(peerId, a.Key))]);
        if (IsAnyViewed) ApplySoon();
    }

    private void ForgetInputs(Func<InputRef, bool> gone)
    {
        lock (_gate)
        {
            _knownInputs.RemoveWhere(i => gone(i));
            foreach (var i in _names.Keys.Where(gone).ToList()) _names.Remove(i);
        }
        Switcher?.Forget(gone);
        SaveOutputSoon();
    }

    // ------------------------------------------------------------------ saved output

    private string OutputPath => Path.Combine(DataDirectory, "output.json");

    private void RestoreOutput()
    {
        if (IsDisplay) ShowSource(); // the output of an earlier role stays saved
        if (Switcher is null || IsDisplay) return;
        _saveTimer = new Timer(_ => SaveOutput());
        if (OutputStore.Load(OutputPath) is not { } saved) return;
        bool Gone(InputRef i) => i.DeviceId != Identity.DeviceId && !IsBrowser(i) && !Trust.TryGet(i.DeviceId, out _);
        lock (_gate)
        {
            _knownInputs.UnionWith(saved.Known.Where(i => !Gone(i)).Take(MaxKnown));
            foreach (var n in saved.Names.Where(n => !Gone(n.Input)).Take(MaxOrder)) _names[n.Input] = (SafeText(n.Device), n.Camera.Length == 0 ? "" : SafeText(n.Camera));
        }
        Switcher.Restore(saved.State);
        Switcher.Forget(Gone);
        RuntimeLog.Info($"output restored inputs={Switcher.Snapshot().Preview.Inputs.Count()} layout={saved.State.Preview.Layout}");
    }

    private void SaveOutputSoon()
    {
        try { _saveTimer?.Change(500, Timeout.Infinite); }
        catch (ObjectDisposedException) { }
    }

    private void SaveOutput()
    {
        if (Switcher is null || IsDisplay) return;
        lock (_saveGate)
        {
            try
            {
                List<InputRef> known;
                List<SavedName> names;
                lock (_gate) (known, names) = ([.. _knownInputs], [.. _names.Select(n => new SavedName(n.Key, n.Value.Device, n.Value.Camera))]);
                var text = OutputStore.Serialize(new SavedOutput(Switcher.Export(), known) { Names = names });
                if (text == _savedOutput) return;
                AtomicFile.WriteAllText(OutputPath, text);
                _savedOutput = text;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                RuntimeLog.Warn($"output state not saved: {RuntimeLog.Describe(ex)}");
            }
        }
    }

    // ------------------------------------------------------------------ QR code over the program

    /// <summary>Address for the QR code of the SharePoint page; null while this PC does not wait there.</summary>
    public string? JoinLink { get; private set; }

    public void SetJoinLink(string? link)
    {
        if (link == JoinLink) return;
        JoinLink = link;
        ShowQr();
        Changed?.Invoke();
    }

    public void SetProgramQr(bool show)
    {
        if (Profile.ShowProgramQr == show) return;
        UpdateProfile(p => p with { ShowProgramQr = show });
        ShowQr();
        Changed?.Invoke();
    }

    private void ShowQr() => Composition?.SetQr(Profile.ShowProgramQr && JoinLink is { } link ? QrCode.Encode(link) : null);

    /// <summary>本番前に確認する: off (default) = the program follows by itself.</summary>
    public void SetConfirmBeforeProgram(bool confirm)
    {
        UpdateProfile(p => p with { ConfirmBeforeProgram = confirm });
        if (Switcher is not null) Switcher.Instant = !confirm;
    }

    // ------------------------------------------------------------------ browser cameras

    private sealed class BrowserInput(InputRef input, string name, ulong origin) : IDisposable
    {
        public InputRef Input { get; } = input;
        public string Name { get; set; } = name;
        public string Camera { get; set; } = "";
        public ulong Origin { get; } = origin;
        public RemoteInputFeed Feed { get; } = new(input, origin);
        public BrowserCameraLease? Owner { get; set; }
        public long DisconnectedAt { get; set; }
        public void Dispose() => Feed.Dispose();
    }

    public static bool IsBrowser(InputRef input) => input.DeviceId.StartsWith(BrowserDevice, StringComparison.Ordinal);

    /// <summary>The part of a camera's picture that is shown in the output.</summary>
    public RectF ShownPart(InputRef input) => Switcher?.LookOf(input).Source.Clamp() ?? RectF.Full;

    /// <summary>Device ids of PCs are hexadecimal, so a browser input can never be taken for one of a PC.</summary>
    public static InputRef BrowserInputRef(string browserId) => new(BrowserDevice + browserId, "camera");

    public IReadOnlyList<BrowserInputView> BrowserInputs()
    {
        lock (_gate)
            return [.. _browserInputs.Values.OrderBy(b => b.Input.DeviceId, StringComparer.Ordinal).Select(b => new BrowserInputView(b.Input, b.Name, b.Camera, b.Owner is not null,
                CompositionEngine.Fresh(b.Feed, TimeSpan.FromSeconds(1)),
                b.Feed.FrameCount, b.Feed.CaptureToDecodeMs.P50, b.Feed.DecodeFailures))];
    }

    // Under _gate. _sceneInputs retains missing/recovering cameras, not just the ones currently drawn.
    private bool ReusableLocked(BrowserInput b) =>
        b.Owner is null && !_sceneInputs.Contains(b.Input) && !_wanted.Contains(b.Input) && !_viewedAlone.ContainsKey(b.Input);

    private BrowserInput? ReusableBrowserLocked() => _browserInputs.Values.Where(ReusableLocked).MinBy(b => b.DisconnectedAt);

    public bool BrowserCameraLimitReached
    {
        get
        {
            lock (_gate) return _browserLimitHit && _browserInputs.Count >= MaxBrowserCameras && ReusableBrowserLocked() is null;
        }
    }

    /// <summary>Attaches the camera of a registered browser. Its frames are marked as received video, so they can be
    /// composed here but never sent on, and the input is never offered to other PCs.</summary>
    internal BrowserCameraLease? OpenBrowserCamera(string browserId, string label, Action requestKeyframe, bool mayGoOnAir = true)
    {
        if (Composition is null) return null;
        var input = BrowserInputRef(browserId);
        BrowserCameraLease? lease = null;
        BrowserInput? retired = null;
        lock (_gate)
        {
            if (_stopping) return null;
            if (!_browserInputs.TryGetValue(input, out var b))
            {
                if (_browserInputs.Count >= MaxBrowserCameras && ReusableBrowserLocked() is { } idle)
                {
                    // Drop only decoder resources. Never revoke trust, remove a saved scene or forget input names.
                    _browserInputs.Remove(idle.Input);
                    Composition.UnregisterFeed(idle.Input);
                    retired = idle;
                }
                if (_browserInputs.Count < MaxBrowserCameras)
                {
                    var used = _browserInputs.Values.Select(x => x.Origin).ToHashSet();
                    var origin = OriginBase(Identity.DeviceId) + 0x2000;
                    while (used.Contains(origin)) origin++;
                    b = new BrowserInput(input, SafeText(label), origin);
                    _browserInputs[input] = b;
                    b.Feed.Turned += () => _ = Task.Run(() => ShowWhole(input));
                }
                _browserLimitHit = b is null;
            }
            if (b is not null)
            {
                b.Name = SafeText(label);
                b.Feed.RestartDecoder();
                b.Feed.LowRate = false;
                lease = new BrowserCameraLease(this, b.Feed, input, b.Origin, requestKeyframe);
                b.Owner = lease; // a reconnect takes over; the older connection can no longer push or reset
                Composition.RegisterFeed(input, lease.Feed);
            }
        }
        if (retired is not null) _ = Task.Run(retired.Dispose);
        if (lease is null)
        {
            Changed?.Invoke();
            return null;
        }
        RuntimeLog.Info("browser camera started");
        OnArrived([input], mayGoOnAir);
        Changed?.Invoke();
        return lease;
    }

    /// <summary>What was cut out of an upright picture is a narrow band of a lying one: a turned phone starts from the whole picture.</summary>
    private void ShowWhole(InputRef input)
    {
        if (_stopping || Switcher is null || Switcher.LookOf(input).Source == RectF.Full) return;
        Switcher.Execute(new AdjustInputCommand("turn-" + Guid.NewGuid().ToString("N"), CommandSource.Api, input, RectF.Full, null));
    }

    private void NameBrowserCamera(BrowserCameraLease lease, string camera)
    {
        lock (_gate)
        {
            if (!_browserInputs.TryGetValue(lease.Input, out var b) || !ReferenceEquals(b.Owner, lease) || b.Camera == camera) return;
            b.Camera = camera;
        }
        Changed?.Invoke();
    }

    // Caller holds _gate until it has finished using the connection's feed.
    private bool OwnsBrowser(BrowserCameraLease lease) =>
        _browserInputs.TryGetValue(lease.Input, out var b) && ReferenceEquals(b.Owner, lease);

    private void CloseBrowserCamera(BrowserCameraLease lease)
    {
        lock (_gate)
        {
            if (!_browserInputs.TryGetValue(lease.Input, out var b) || !ReferenceEquals(b.Owner, lease)) return;
            b.Owner = null;
            b.DisconnectedAt = ++_browserDisconnectOrder;
            if (ReusableLocked(b)) _browserLimitHit = false;
            b.Feed.Reset(); // 接続待ち instead of a frozen picture; the place in the output is kept
        }
        RuntimeLog.Info("browser camera ended");
        Changed?.Invoke();
    }

    internal void RemoveBrowser(string browserId)
    {
        var input = BrowserInputRef(browserId);
        BrowserInput? b;
        lock (_gate)
        {
            if (_browserInputs.Remove(input, out b))
            {
                Composition?.UnregisterFeed(input);
                _browserLimitHit = false;
            }
        }
        ForgetInputs(i => i == input);
        if (b is not null) _ = Task.Run(b.Dispose); // joins the decode thread
        Changed?.Invoke();
    }

    internal sealed class BrowserCameraLease : LanCamera.Remote.IBrowserCamera
    {
        private readonly LanCameraNode _owner;
        private readonly Action _requestKeyframe;
        private readonly ulong _origin;
        private readonly long _initialFrames;
        private long _sequence;
        private long _jpegFailures;

        public BrowserCameraLease(LanCameraNode owner, RemoteInputFeed feed, InputRef input, ulong origin, Action requestKeyframe)
        {
            (_owner, Feed, Input, _origin, _requestKeyframe) = (owner, feed, input, origin, requestKeyframe);
            _initialFrames = feed.FrameCount;
            feed.KeyframeNeeded += _requestKeyframe;
        }

        public RemoteInputFeed Feed { get; }
        public InputRef Input { get; }

        public void Describe(string camera) => _owner.NameBrowserCamera(this, SafeText(camera));

        public long DecodedFrames
        {
            get
            {
                lock (_owner._gate) return _owner.OwnsBrowser(this) ? Feed.FrameCount - _initialFrames : 0;
            }
        }

        public void SetLowRate(bool enabled)
        {
            lock (_owner._gate)
                if (_owner.OwnsBrowser(this)) Feed.LowRate = enabled;
        }

        // The browser's clock is not ours: the arrival time stands for the capture time.
        public void PushH264(ReadOnlySpan<byte> accessUnit, bool keyframe)
        {
            lock (_owner._gate)
                if (_owner.OwnsBrowser(this)) Feed.Push(accessUnit, MediaLibrary.Now100ns(), ++_sequence, keyframe);
        }

        public void PushJpeg(ReadOnlySpan<byte> jpeg)
        {
            lock (_owner._gate)
                if (!_owner.OwnsBrowser(this)) return;
            try
            {
                using var frame = VideoFrame.FromJpeg(jpeg);
                frame.SetMeta(MediaLibrary.Now100ns(), ++_sequence, _origin, 0);
                lock (_owner._gate)
                    if (_owner.OwnsBrowser(this)) Feed.PublishDecoded(frame);
            }
            catch (NativeMediaException ex)
            {
                if (_jpegFailures++ % 100 == 0) RuntimeLog.Warn($"browser picture refused: {RuntimeLog.Describe(ex)}");
            }
        }

        public void Dispose()
        {
            Feed.KeyframeNeeded -= _requestKeyframe;
            _owner.CloseBrowserCamera(this);
        }
    }
}
