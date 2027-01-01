using System.Diagnostics;
using LanCamera.Core;
using LanCamera.Runtime.Native;

namespace LanCamera.Runtime.Media;

public sealed record CompositionOptions
{
    public int DefaultWidth { get; init; } = 1920;
    public int DefaultHeight { get; init; } = 1080;
    public int Fps { get; init; } = 30;
    public int MonitorWidth { get; init; } = 640;
    public int MonitorHeight { get; init; } = 360;
    public int MonitorFps { get; init; } = 15;
    public TimeSpan StaleAfter { get; init; } = TimeSpan.FromMilliseconds(1000);
    /// <summary>Virtual-camera channel for the program output, or null for none.</summary>
    public string? OutputChannel { get; init; } = "LanCamera";
    public bool ForceWarp { get; init; }
}

public sealed record MonitorImage(byte[] Bgra, int Width, int Height, long StateVersion);

public sealed record CompositionStats(
    long ProgramFrames,
    long ProgramUpdates,
    long ProgramRepeats,
    long Written,
    double LatencyP50,
    double LatencyP95,
    double LatencyMax,
    double RenderP50,
    double RenderP95,
    long PacerSkipped,
    int OutputWidth,
    int OutputHeight,
    bool ConsumerActive,
    string Adapter,
    bool GpuHardware,
    bool OutputOwnerBusy = false);

/// <summary>
/// Receiver-side render loop. Program and preview are rendered from separate scene snapshots of the
/// <see cref="Switcher"/>; only the program output goes to the virtual camera (design 3, 提案15).
/// Inputs whose frames stop for longer than <see cref="CompositionOptions.StaleAfter"/> are cleared so the
/// compositor draws "接続待ち" for that slot only — a frozen pre-failure image is never kept.
/// </summary>
public sealed class CompositionEngine : IDisposable
{
    private const int MissingSlot = GpuCompositor.MaxSlots - 1, QrSlot = MissingSlot - 1;
    private const double QrHeight = 0.3, QrGap = 0.02; // of the picture

    private readonly Switcher _switcher;
    private readonly CompositionOptions _options;
    private readonly object _gate = new();
    private readonly Dictionary<InputRef, (int Slot, IFrameFeed Feed)> _feeds = [];
    private readonly double[] _shapes = new double[GpuCompositor.MaxSlots]; // width / height of the last picture
    private readonly (long Seq, long Capture, bool Present)[] _uploaded = new (long, long, bool)[GpuCompositor.MaxSlots];
    private readonly RollingStats _latency = new(900);
    private readonly RollingStats _render = new(900);
    private readonly CancellationTokenSource _cts = new();
    private readonly Thread _thread;
    private GpuCompositor? _compositor;
    private VirtualCameraWriter? _writer;
    private long _programFrames, _updates, _repeats, _written, _pacerSkipped;
    private long _lastOutputCapture;
    private int _outW, _outH;
    private bool _consumerActive;
    private bool _outputBusy;
    private string _adapter = "";
    private bool _gpuHw;
    private long _pressureUntil;
    private long _slowTicks;
    internal long SlowTicks => Interlocked.Read(ref _slowTicks);
    private long _lastSkipped;
    private VideoFrame? _cached;
    private List<SlotLayer>? _cachedLayers;
    private long _uploads, _cachedUploads;
    private int _monitorTick;
    private QrCode? _qr, _qrShown;
    private GpuCompositor? _qrOn;

    public CompositionEngine(Switcher switcher, CompositionOptions? options = null)
    {
        _switcher = switcher ?? throw new ArgumentNullException(nameof(switcher));
        _options = options ?? new CompositionOptions();
        _outW = _options.DefaultWidth;
        _outH = _options.DefaultHeight;
        _thread = new Thread(Run) { IsBackground = true, Name = "LanCamera compositor",
            Priority = Environment.ProcessorCount <= 2 ? ThreadPriority.Normal : ThreadPriority.AboveNormal };
    }

    public event Action<MonitorImage>? PreviewMonitor;
    public event Action<MonitorImage>? WebPreviewMonitor;
    private long _webPreviewAt;
    public event Action<MonitorImage>? ProgramMonitor;
    /// <summary>Raised on the render thread with each program frame (borrowed). For tests/inspection.</summary>
    public event Action<VideoFrame>? ProgramFrame;

    public string? LastError { get; private set; }
    public long MissedTicks => Interlocked.Read(ref _pacerSkipped);
    internal bool HasHeadroom => Stopwatch.GetTimestamp() >= Volatile.Read(ref _pressureUntil);
    internal volatile bool CpuSaturated;
    /// <summary>The computer has no time left: pictures that are only for viewing should be thinned out.</summary>
    public bool IsCpuSaturated => CpuSaturated;

    internal bool IsRenderThread => Thread.CurrentThread == _thread;

    public void Start() => _thread.Start();

    public void RegisterFeed(InputRef input, IFrameFeed feed)
    {
        lock (_gate)
        {
            if (_feeds.TryGetValue(input, out var existing))
            {
                _feeds[input] = (existing.Slot, feed);
                _uploaded[existing.Slot] = default;
                return;
            }
            var used = _feeds.Values.Select(v => v.Slot).ToHashSet();
            var slot = Enumerable.Range(0, QrSlot).FirstOrDefault(i => !used.Contains(i), -1);
            if (slot < 0) throw new InvalidOperationException("too many inputs");
            _feeds[input] = (slot, feed);
            _uploaded[slot] = default;
        }
    }

    public void UnregisterFeed(InputRef input)
    {
        lock (_gate)
        {
            if (_feeds.Remove(input, out var e)) _uploaded[e.Slot] = (0, 0, true); // forces clearing on next tick
        }
    }

    public IReadOnlyList<InputRef> Inputs
    {
        get { lock (_gate) return [.. _feeds.Keys]; }
    }

    /// <summary>Drawn over the bottom right of the program, never of the preview. Null: none.</summary>
    public void SetQr(QrCode? qr) => Volatile.Write(ref _qr, qr);

    private void UploadQr(GpuCompositor comp)
    {
        var qr = Volatile.Read(ref _qr);
        if (ReferenceEquals(qr, _qrShown) && ReferenceEquals(comp, _qrOn)) return;
        if (qr is null) comp.SetInput(QrSlot, null);
        else
        {
            const int quiet = 4, dot = 8;
            var size = (qr.Size + quiet * 2) * dot;
            var pixels = new byte[size * size * 4];
            Array.Fill(pixels, (byte)255);
            for (var y = 0; y < size; y++)
                for (var x = 0; x < size; x++)
                {
                    var (mx, my) = (x / dot - quiet, y / dot - quiet);
                    if (mx >= 0 && my >= 0 && mx < qr.Size && my < qr.Size && qr[mx, my]) pixels.AsSpan((y * size + x) * 4, 3).Clear();
                }
            using var frame = VideoFrame.FromBgra(pixels, size * 4, size, size);
            comp.SetInput(QrSlot, frame);
        }
        _uploads++;
        (_qrShown, _qrOn) = (qr, comp);
    }

    private List<SlotLayer> WithQr(List<SlotLayer> layers, double shape)
    {
        if (_qrShown is null) return layers;
        var width = QrHeight / shape;
        return [.. layers, new SlotLayer(QrSlot, RectF.Full, new RectF((float)(1 - QrGap / shape - width), (float)(1 - QrGap - QrHeight), (float)width, (float)QrHeight), ColorAdjust.None, 1, false)];
    }

    /// <summary>An input is ready when its feed delivered a frame within the stale window (used by Take).</summary>
    public bool IsReady(InputRef input)
    {
        IFrameFeed? feed;
        lock (_gate) feed = _feeds.TryGetValue(input, out var e) ? e.Feed : null;
        if (feed is null) return false;
        return Fresh(feed, _options.StaleAfter);
    }

    internal static bool Fresh(IFrameFeed feed, TimeSpan limit)
    {
        // A 1 fps presentation has no jitter budget with the normal one-second cutoff.
        if (feed is RemoteInputFeed { LowRate: true }) limit += TimeSpan.FromMilliseconds(300);
        var last = feed.LastFrameTimestamp;
        return last != 0 && Stopwatch.GetElapsedTime(last) < limit;
    }

    public CompositionStats Stats()
    {
        var l = _latency.Summary();
        var r = _render.Summary();
        return new(Interlocked.Read(ref _programFrames), Interlocked.Read(ref _updates), Interlocked.Read(ref _repeats), Interlocked.Read(ref _written),
            l.P50, l.P95, l.Max, r.P50, r.P95, Interlocked.Read(ref _pacerSkipped), _outW, _outH, _consumerActive, _adapter, _gpuHw, _outputBusy);
    }

    private void Run()
    {
        using var com = new ComApartment();
        try
        {
            _compositor = new GpuCompositor(_options.ForceWarp);
            _adapter = _compositor.Adapter;
            _gpuHw = _compositor.IsHardware;
            if (!string.IsNullOrEmpty(_options.OutputChannel)) _writer = new VirtualCameraWriter(_options.OutputChannel);
            RuntimeLog.Info($"compositor adapter={_adapter} hw={_gpuHw} output={_options.OutputChannel ?? "none"}");
        }
        catch (Exception ex) when (ex is NativeMediaException or DllNotFoundException or EntryPointNotFoundException)
        {
            LastError = ex.Message;
            RuntimeLog.Error("compositor init", ex);
            return;
        }
        // Preview keeps its small size; the program is as large as the output while it fills a screen.
        var monitorEvery = Math.Max(1, _options.Fps / Math.Max(1, _options.MonitorFps));
        long tick = 0;
        var previewBuf = new byte[_options.MonitorWidth * _options.MonitorHeight * 4];
        byte[] programBuf = [];
        using var pacer = new PrecisePacer(_options.Fps);
        var ct = _cts.Token;
        var failures = 0;
        while (pacer.Wait(ct))
        {
            try
            {
                if (pacer.Skipped != _lastSkipped)
                {
                    _lastSkipped = pacer.Skipped;
                    _pressureUntil = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 2;
                }
                var (mw, mh) = LargeMonitor ? (_options.DefaultWidth, _options.DefaultHeight) : (_options.MonitorWidth, _options.MonitorHeight);
                if (programBuf.Length != mw * mh * 4) programBuf = new byte[mw * mh * 4];
                RenderTick(tick++ % monitorEvery == 0 || LargeMonitor, previewBuf, programBuf, mw, mh, pacer);
                failures = 0;
                LastError = null;
            }
            catch (NativeMediaException ex)
            {
                ClearCache();
                LastError = ex.Message;
                RuntimeLog.Error("render", ex);
                if (++failures >= 2)
                {
                    try
                    {
                        var replacement = new GpuCompositor(_options.ForceWarp || failures >= 4);
                        _compositor.Dispose();
                        _compositor = replacement;
                        _adapter = replacement.Adapter;
                        _gpuHw = replacement.IsHardware;
                        Array.Clear(_uploaded);
                        RuntimeLog.Info($"compositor recovered hw={_gpuHw}");
                    }
                    catch (NativeMediaException retry) { LastError = retry.Message; }
                }
                ct.WaitHandle.WaitOne(Math.Min(failures, 5) * 100);
            }
            Interlocked.Exchange(ref _pacerSkipped, pacer.Skipped);
        }
        ClearCache();
        _writer?.Dispose();
        _compositor.Dispose();
    }

    private void ClearCache()
    {
        _cached?.Dispose();
        _cached = null;
        _cachedLayers = null;
    }

    // Avoid a second GPU readback for an unchanged image. Publication still gets a
    // new channel sequence, while the original capture time remains measurable.
    private VideoFrame RenderProgram(GpuCompositor comp, List<SlotLayer> layers, List<SlotLayer>? target, float mix)
    {
        var cache = target is null && (CpuSaturated || Environment.ProcessorCount <= 2 || !HasHeadroom);
        if (cache && _cached is not null && _cachedUploads == _uploads &&
            _cached.Width == _outW && _cached.Height == _outH && layers.SequenceEqual(_cachedLayers!))
            return _cached.AddRef();
        ClearCache();
        var frame = comp.RenderNv12(layers, target, mix, _outW, _outH);
        if (cache)
        {
            _cached = frame.AddRef();
            _cachedLayers = layers;
            _cachedUploads = _uploads;
        }
        return frame;
    }

    /// <summary>The program picture for the window has the size and the rate of the output: it fills a screen.</summary>
    public bool LargeMonitor { get => _largeMonitor; set => _largeMonitor = value; }
    private volatile bool _largeMonitor;

    private void RenderTick(bool monitors, byte[] previewBuf, byte[] programBuf, int programWidth, int programHeight, PrecisePacer pacer)
    {
        var comp = _compositor!;
        var start = Stopwatch.GetTimestamp();
        var snap = _switcher.Tick();
        if (monitors && (CpuSaturated || start < _pressureUntil)) monitors = ++_monitorTick % 3 == 0;
        var active = snap.Program.Inputs.ToHashSet();
        if (snap.TransitionTarget is { } target) active.UnionWith(target.Inputs);
        var webPreview = monitors && !snap.Instant && WebPreviewMonitor is not null &&
            (_webPreviewAt == 0 || Stopwatch.GetElapsedTime(_webPreviewAt).TotalMilliseconds >= 230) ? WebPreviewMonitor : null;
        if (monitors && (PreviewMonitor is not null || webPreview is not null)) active.UnionWith(snap.Preview.Inputs);
        UploadInputs(comp, active);
        UploadQr(comp);
        Dictionary<InputRef, int> slots;
        lock (_gate) slots = _feeds.ToDictionary(kv => kv.Key, kv => kv.Value.Slot);

        if (_writer is not null)
        {
            var (w, h, consumer, open) = _writer.Request();
            _consumerActive = open && consumer;
            var busy = _writer.OwnerBusy;
            if (busy != _outputBusy)
            {
                _outputBusy = busy;
                if (busy) RuntimeLog.Warn($"output channel {_writer.Channel} is owned by another process; not writing");
                else RuntimeLog.Info($"output channel {_writer.Channel} acquired");
            }
            if (open && w > 0 && h > 0 && (w != _outW || h != _outH))
            {
                _outW = w;
                _outH = h;
            }
        }
        // The output size is known only now; every picture keeps its own shape inside its cell.
        var shape = (double)_outW / _outH;
        var a = WithQr(ToLayers(snap.Shown, slots, shape), shape);
        var b = snap.ShownTarget is null ? null : WithQr(ToLayers(snap.ShownTarget, slots, shape), shape);
        var sw = Stopwatch.StartNew();
        using (var frame = RenderProgram(comp, a, b, snap.TransitionMix))
        {
            _render.Add(sw.Elapsed.TotalMilliseconds);
            Interlocked.Increment(ref _programFrames);
            var capture = frame.Capture100ns;
            var anyLive = a.Any(l => l.Slot < QrSlot && _uploaded[l.Slot].Present);
            if (anyLive && capture != _lastOutputCapture)
            {
                Interlocked.Increment(ref _updates);
                _latency.Add((MediaLibrary.Now100ns() - capture) / 10_000.0);
            }
            else
            {
                Interlocked.Increment(ref _repeats);
            }
            _lastOutputCapture = capture;
            if (_writer is not null && _writer.Write(frame)) Interlocked.Increment(ref _written);
            pacer.Published();
            ProgramFrame?.Invoke(frame);
        }
        if (Stopwatch.GetElapsedTime(start).TotalSeconds * _options.Fps >= 0.8)
        {
            Interlocked.Increment(ref _slowTicks);
            _pressureUntil = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 2;
            return;
        }
        if (!monitors) return;
        var mw = _options.MonitorWidth;
        var mh = _options.MonitorHeight;
        var monitorShape = (double)mw / mh;
        var programShape = (double)programWidth / programHeight;
        // Taken once: the window detaches its handlers from another thread at any time.
        var (programMonitor, previewMonitor) = (ProgramMonitor, PreviewMonitor);
        if (programMonitor is not null)
        {
            if (Math.Abs(programShape - shape) > 0.01)
            {
                a = WithQr(ToLayers(snap.Shown, slots, programShape), programShape);
                b = snap.ShownTarget is null ? null : WithQr(ToLayers(snap.ShownTarget, slots, programShape), programShape);
            }
            comp.RenderBgra(a, b, snap.TransitionMix, programWidth, programHeight, programBuf, programWidth * 4);
            programMonitor(new MonitorImage(programBuf, programWidth, programHeight, snap.StateVersion));
        }
        if (previewMonitor is not null || webPreview is not null)
        {
            comp.RenderBgra(ToLayers(snap.Preview, slots, monitorShape), null, 0, mw, mh, previewBuf, mw * 4);
            var image = new MonitorImage(previewBuf, mw, mh, snap.StateVersion);
            previewMonitor?.Invoke(image);
            if (webPreview is not null)
            {
                _webPreviewAt = Stopwatch.GetTimestamp();
                webPreview(image);
            }
        }
    }

    private void UploadInputs(GpuCompositor comp, HashSet<InputRef> active)
    {
        KeyValuePair<InputRef, (int Slot, IFrameFeed Feed)>[] feeds;
        lock (_gate) feeds = [.. _feeds];
        var live = new bool[GpuCompositor.MaxSlots];
        foreach (var (input, entry) in feeds)
        {
            var (slot, feed) = entry;
            live[slot] = true;
            if (!active.Contains(input)) continue;
            if (!Fresh(feed, _options.StaleAfter))
            {
                if (_uploaded[slot].Present || _uploaded[slot] == default)
                {
                    comp.SetInput(slot, null);
                    _uploads++;
                    _uploaded[slot] = (-1, -1, false);
                }
                continue;
            }
            using var f = feed.AcquireLatest();
            if (f is null) continue;
            var seq = f.Sequence;
            var cap = f.Capture100ns;
            if (_uploaded[slot].Present && _uploaded[slot].Seq == seq && _uploaded[slot].Capture == cap) continue;
            comp.SetInput(slot, f);
            _uploads++;
            _uploaded[slot] = (seq, cap, true);
            _shapes[slot] = (double)f.Width / f.Height;
        }
        for (var s = 0; s < GpuCompositor.MaxSlots; s++)
        {
            if (!live[s] && _uploaded[s] != default)
            {
                comp.SetInput(s, null);
                _uploads++;
                _uploaded[s] = default;
            }
        }
    }

    private List<SlotLayer> ToLayers(Scene scene, Dictionary<InputRef, int> slots, double outputShape)
        => [.. scene.Layers.Take(Layouts.MaxLayers).Select(l => slots.TryGetValue(l.Input, out var s) && _uploaded[s].Present
            ? new SlotLayer(s, l.Source, l.Dest.FitPicture(_shapes[s] * l.Source.W / l.Source.H, outputShape), l.Adjust, l.Opacity, l.Border)
            : new SlotLayer(slots.TryGetValue(l.Input, out s) ? s : MissingSlot, l.Source, l.Dest, l.Adjust, l.Opacity, l.Border))];

    public void Dispose()
    {
        _cts.Cancel();
        if (_thread.IsAlive) _thread.Join(3000);
        _cts.Dispose();
    }
}

/// <summary>Initialises COM (MTA) on a worker thread for native media objects.</summary>
internal sealed partial class ComApartment : IDisposable
{
    private readonly bool _ok;

    public ComApartment()
    {
        _ok = CoInitializeEx(0, 0) >= 0; // COINIT_MULTITHREADED
    }

    public void Dispose()
    {
        if (_ok) CoUninitialize();
    }

    [System.Runtime.InteropServices.LibraryImport("ole32.dll")]
    private static partial int CoInitializeEx(nint reserved, uint coinit);

    [System.Runtime.InteropServices.LibraryImport("ole32.dll")]
    private static partial void CoUninitialize();
}
