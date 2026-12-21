using System.Diagnostics;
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
public sealed record InputListItem(InputRef Input, InputKind Kind, string Name, string State);

public sealed record BrowserInputView(InputRef Input, string Name, bool Connected, bool Receiving, long Frames, double DecodeP50Ms, long Refused);

/// <summary>
/// v0.1.0: viewing (tiles and controller pages), automatic use of arriving cameras, the saved output, and cameras
/// of registered browsers.
/// </summary>
public sealed partial class LanCameraNode
{
    /// <summary>Received inputs shown only for viewing; the compositor has 31 slots in total.</summary>
    private const int MaxViewed = 16;
    private const int MaxBrowserCameras = 8;
    private const int MaxKnown = 512;
    private const string BrowserDevice = "browser-";

    private readonly Dictionary<InputRef, BrowserInput> _browserInputs = [];
    private readonly HashSet<InputRef> _knownInputs = [];
    private readonly object _saveGate = new();
    private Timer? _saveTimer;
    private string _savedOutput = "";
    private int _viewers;

    // ------------------------------------------------------------------ viewing

    /// <summary>Someone looks at the tiles (this PC's window, a controller page): own cameras are captured and the
    /// cameras of connected PCs received at low quality until the lease is disposed.</summary>
    public IDisposable BeginViewing()
    {
        Interlocked.Increment(ref _viewers);
        ApplySoon();
        return new ViewLease(this);
    }

    public bool IsViewed => Volatile.Read(ref _viewers) > 0;

    private sealed class ViewLease(LanCameraNode owner) : IDisposable
    {
        private int _done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) != 0) return;
            Interlocked.Decrement(ref owner._viewers);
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
        if (!IsViewed) return [];
        var own = Sources.Sources.Where(s => s.Present).Select(s => LocalInput(s.Key));
        return Composition is null ? own : own.Concat(ArrivedInputs().Take(MaxViewed));
    }

    private IEnumerable<InputRef> ArrivedInputs() =>
        _peerInputs.SelectMany(p => p.Value.Where(a => IsValidKey(a.Key)).Select(a => new InputRef(p.Key, a.Key)));

    /// <summary>Latest picture of any input, for viewing (caller disposes). <paramref name="frameCount"/> identifies the picture.</summary>
    public VideoFrame? AcquireView(InputRef input, long after, out long frameCount)
    {
        var feed = FeedOf(input);
        frameCount = feed?.FrameCount ?? 0;
        if (feed is null || frameCount == after || feed.LastFrameTimestamp == 0) return null;
        // An input that stopped delivering has no current picture.
        return Stopwatch.GetElapsedTime(feed.LastFrameTimestamp) > TimeSpan.FromSeconds(1) ? null : feed.AcquireLatest();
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
        foreach (var s in Sources.Sources.Where(s => s.Present))
            list.Add(new(LocalInput(s.Key), InputKind.Own, $"{s.DisplayName}（この端末）", LocalSourceStatusText.Ja(s.Status)));
        var remote = RemoteInputs().ToDictionary(v => v.Input);
        foreach (var p in Peers())
            foreach (var a in p.Inputs.Where(a => IsValidKey(a.Key)).DistinctBy(a => a.Key))
            {
                var r = new InputRef(p.DeviceId, a.Key);
                list.Add(new(r, InputKind.Pc, $"{SafeText(a.Name)}（{p.Name}）", remote.TryGetValue(r, out var v) ? v.State : p.Connected ? "未受信" : "接続待ち"));
            }
        foreach (var b in BrowserInputs().Where(b => b.Connected))
            list.Add(new(b.Input, InputKind.Browser, $"{b.Name}（ブラウザー）", b.Receiving ? "受信中" : "開始中"));
        var listed = list.Select(i => i.Input).ToHashSet();
        foreach (var i in Switcher?.Snapshot().Preview.Inputs ?? [])
        {
            if (!listed.Add(i)) continue;
            var kind = i.DeviceId == Identity.DeviceId ? InputKind.Own : IsBrowser(i) ? InputKind.Browser : InputKind.Pc;
            list.Add(new(i, kind, AwayName(i, kind), "接続待ち"));
        }
        return list;
    }

    private string AwayName(InputRef i, InputKind kind)
    {
        lock (_gate)
            if (_browserInputs.TryGetValue(i, out var b)) return $"{b.Name}（ブラウザー）";
        return kind switch
        {
            InputKind.Own => "カメラ（この端末）",
            InputKind.Browser => "カメラ（ブラウザー）",
            _ => $"カメラ（{(Trust.TryGet(i.DeviceId, out var p) ? p!.DisplayName : "不明な端末")}）",
        };
    }

    // ------------------------------------------------------------------ automatic use

    /// <summary>The other side offered these inputs. A camera seen for the first time goes to the output when there is
    /// room; one the user took out does not come back by itself.</summary>
    private void OnArrived(IReadOnlyCollection<InputRef> inputs)
    {
        if (Switcher is null || inputs.Count == 0) return;
        List<InputRef> fresh;
        lock (_gate) fresh = [.. inputs.Where(i => _knownInputs.Count < MaxKnown && _knownInputs.Add(i))];
        if (fresh.Count == 0) return;
        if (Profile.AutoUseReceived)
            foreach (var i in fresh)
                Switcher.Execute(new UseInputCommand("auto-" + Guid.NewGuid().ToString("N"), CommandSource.Api, i, true, Auto: true));
        SaveOutputSoon();
    }

    private void OnPeerInputs(string peerId)
    {
        OnArrived([.. (_peerInputs.GetValueOrDefault(peerId) ?? []).Where(a => IsValidKey(a.Key)).Select(a => new InputRef(peerId, a.Key))]);
        if (IsViewed) ApplySoon();
    }

    private void ForgetInputs(Func<InputRef, bool> gone)
    {
        lock (_gate) _knownInputs.RemoveWhere(i => gone(i));
        Switcher?.Forget(gone);
        SaveOutputSoon();
    }

    // ------------------------------------------------------------------ saved output

    private string OutputPath => Path.Combine(DataDirectory, "output.json");

    private void RestoreOutput()
    {
        if (Switcher is null) return;
        _saveTimer = new Timer(_ => SaveOutput());
        if (OutputStore.Load(OutputPath) is not { } saved) return;
        bool Gone(InputRef i) => i.DeviceId != Identity.DeviceId && !IsBrowser(i) && !Trust.TryGet(i.DeviceId, out _);
        lock (_gate) _knownInputs.UnionWith(saved.Known.Where(i => !Gone(i)).Take(MaxKnown));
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
        if (Switcher is null) return;
        lock (_saveGate)
        {
            try
            {
                List<InputRef> known;
                lock (_gate) known = [.. _knownInputs];
                var text = OutputStore.Serialize(new SavedOutput(Switcher.Export(), known));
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
        public ulong Origin { get; } = origin;
        public RemoteInputFeed Feed { get; } = new(input, origin);
        public BrowserCameraLease? Owner { get; set; }
        public void Dispose() => Feed.Dispose();
    }

    public static bool IsBrowser(InputRef input) => input.DeviceId.StartsWith(BrowserDevice, StringComparison.Ordinal);

    /// <summary>Device ids of PCs are hexadecimal, so a browser input can never be taken for one of a PC.</summary>
    public static InputRef BrowserInputRef(string browserId) => new(BrowserDevice + browserId, "camera");

    public IReadOnlyList<BrowserInputView> BrowserInputs()
    {
        lock (_gate)
            return [.. _browserInputs.Values.OrderBy(b => b.Input.DeviceId, StringComparer.Ordinal).Select(b => new BrowserInputView(b.Input, b.Name, b.Owner is not null,
                b.Feed.LastFrameTimestamp != 0 && Stopwatch.GetElapsedTime(b.Feed.LastFrameTimestamp) < TimeSpan.FromSeconds(1),
                b.Feed.FrameCount, b.Feed.CaptureToDecodeMs.P50, b.Feed.DecodeFailures))];
    }

    /// <summary>Attaches the camera of a registered browser. Its frames are marked as received video, so they can be
    /// composed here but never sent on, and the input is never offered to other PCs.</summary>
    internal BrowserCameraLease? OpenBrowserCamera(string browserId, string label, Action requestKeyframe)
    {
        if (Composition is null) return null;
        var input = BrowserInputRef(browserId);
        BrowserCameraLease lease;
        lock (_gate)
        {
            if (!_browserInputs.TryGetValue(input, out var b))
            {
                if (_browserInputs.Count >= MaxBrowserCameras) return null;
                var used = _browserInputs.Values.Select(x => x.Origin).ToHashSet();
                var origin = OriginBase(Identity.DeviceId) + 0x2000;
                while (used.Contains(origin)) origin++;
                b = new BrowserInput(input, SafeText(label), origin);
                _browserInputs[input] = b;
            }
            b.Name = SafeText(label);
            lease = new BrowserCameraLease(this, b.Feed, input, b.Origin, requestKeyframe);
            b.Owner = lease; // a reconnect takes over; the older connection can no longer push or reset
            b.Feed.RestartDecoder();
        }
        Composition.RegisterFeed(input, lease.Feed);
        RuntimeLog.Info("browser camera started");
        OnArrived([input]);
        Changed?.Invoke();
        return lease;
    }

    private bool OwnsBrowser(BrowserCameraLease lease)
    {
        lock (_gate) return _browserInputs.TryGetValue(lease.Input, out var b) && ReferenceEquals(b.Owner, lease);
    }

    private void CloseBrowserCamera(BrowserCameraLease lease)
    {
        lock (_gate)
        {
            if (!_browserInputs.TryGetValue(lease.Input, out var b) || !ReferenceEquals(b.Owner, lease)) return;
            b.Owner = null;
            b.Feed.Reset(); // 接続待ち instead of a frozen picture; the place in the output is kept
        }
        RuntimeLog.Info("browser camera ended");
        Changed?.Invoke();
    }

    internal void RemoveBrowser(string browserId)
    {
        var input = BrowserInputRef(browserId);
        BrowserInput? b;
        lock (_gate) _browserInputs.Remove(input, out b);
        Composition?.UnregisterFeed(input);
        ForgetInputs(i => i == input);
        if (b is not null) _ = Task.Run(b.Dispose); // joins the decode thread
        Changed?.Invoke();
    }

    internal sealed class BrowserCameraLease : LanCamera.Remote.IBrowserCamera
    {
        private readonly LanCameraNode _owner;
        private readonly Action _requestKeyframe;
        private readonly ulong _origin;
        private long _sequence;
        private long _jpegFailures;

        public BrowserCameraLease(LanCameraNode owner, RemoteInputFeed feed, InputRef input, ulong origin, Action requestKeyframe)
        {
            (_owner, Feed, Input, _origin, _requestKeyframe) = (owner, feed, input, origin, requestKeyframe);
            feed.KeyframeNeeded += _requestKeyframe;
        }

        public RemoteInputFeed Feed { get; }
        public InputRef Input { get; }

        // The browser's clock is not ours: the arrival time stands for the capture time.
        public void PushH264(ReadOnlySpan<byte> accessUnit, bool keyframe)
        {
            if (_owner.OwnsBrowser(this)) Feed.Push(accessUnit, MediaLibrary.Now100ns(), ++_sequence, keyframe);
        }

        public void PushJpeg(ReadOnlySpan<byte> jpeg)
        {
            if (!_owner.OwnsBrowser(this)) return;
            try
            {
                using var frame = VideoFrame.FromJpeg(jpeg);
                frame.SetMeta(MediaLibrary.Now100ns(), ++_sequence, _origin, 0);
                Feed.PublishDecoded(frame);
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
