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
    private const int MissingSlot = GpuCompositor.MaxSlots - 1;

    private readonly Switcher _switcher;
    private readonly CompositionOptions _options;
    private readonly object _gate = new();
    private readonly Dictionary<InputRef, (int Slot, IFrameFeed Feed)> _feeds = [];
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

    public CompositionEngine(Switcher switcher, CompositionOptions? options = null)
    {
        _switcher = switcher ?? throw new ArgumentNullException(nameof(switcher));
        _options = options ?? new CompositionOptions();
        _outW = _options.DefaultWidth;
        _outH = _options.DefaultHeight;
        _thread = new Thread(Run) { IsBackground = true, Name = "LanCamera compositor", Priority = ThreadPriority.Highest };
    }

    public event Action<MonitorImage>? PreviewMonitor;
    public event Action<MonitorImage>? ProgramMonitor;
    /// <summary>Raised on the render thread with each program frame (borrowed). For tests/inspection.</summary>
    public event Action<VideoFrame>? ProgramFrame;

    public string? LastError { get; private set; }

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
            var slot = Enumerable.Range(0, MissingSlot).FirstOrDefault(i => !used.Contains(i), -1);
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

    /// <summary>An input is ready when its feed delivered a frame within the stale window (used by Take).</summary>
    public bool IsReady(InputRef input)
    {
        IFrameFeed? feed;
        lock (_gate) feed = _feeds.TryGetValue(input, out var e) ? e.Feed : null;
        if (feed is null) return false;
        var last = feed.LastFrameTimestamp;
        return last != 0 && Stopwatch.GetElapsedTime(last) < _options.StaleAfter;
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
        var monitorEvery = Math.Max(1, _options.Fps / Math.Max(1, _options.MonitorFps));
        long tick = 0;
        var previewBuf = new byte[_options.MonitorWidth * _options.MonitorHeight * 4];
        var programBuf = new byte[_options.MonitorWidth * _options.MonitorHeight * 4];
        using var pacer = new PrecisePacer(_options.Fps);
        var ct = _cts.Token;
        while (pacer.Wait(ct))
        {
            try
            {
                RenderTick(tick++ % monitorEvery == 0, previewBuf, programBuf);
            }
            catch (NativeMediaException ex)
            {
                LastError = ex.Message;
                RuntimeLog.Error("render", ex);
                Thread.Sleep(100);
            }
            Interlocked.Exchange(ref _pacerSkipped, pacer.Skipped);
        }
        _writer?.Dispose();
        _compositor.Dispose();
    }

    private void RenderTick(bool monitors, byte[] previewBuf, byte[] programBuf)
    {
        var comp = _compositor!;
        var snap = _switcher.Tick();
        UploadInputs(comp);
        Dictionary<InputRef, int> slots;
        lock (_gate) slots = _feeds.ToDictionary(kv => kv.Key, kv => kv.Value.Slot);

        var a = ToLayers(snap.Program, slots);
        var b = snap.TransitionTarget is null ? null : ToLayers(snap.TransitionTarget, slots);
        if (_writer is not null)
        {
            var (w, h, active, open) = _writer.Request();
            _consumerActive = open && active;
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
        var sw = Stopwatch.StartNew();
        using (var frame = comp.RenderNv12(a, b, snap.TransitionMix, _outW, _outH))
        {
            _render.Add(sw.Elapsed.TotalMilliseconds);
            Interlocked.Increment(ref _programFrames);
            var capture = frame.Capture100ns;
            var anyLive = a.Any(l => l.Slot != MissingSlot && _uploaded[l.Slot].Present);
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
            ProgramFrame?.Invoke(frame);
        }
        if (!monitors) return;
        var mw = _options.MonitorWidth;
        var mh = _options.MonitorHeight;
        if (ProgramMonitor is not null)
        {
            comp.RenderBgra(a, b, snap.TransitionMix, mw, mh, programBuf, mw * 4);
            ProgramMonitor(new MonitorImage(programBuf, mw, mh, snap.StateVersion));
        }
        if (PreviewMonitor is not null)
        {
            comp.RenderBgra(ToLayers(snap.Preview, slots), null, 0, mw, mh, previewBuf, mw * 4);
            PreviewMonitor(new MonitorImage(previewBuf, mw, mh, snap.StateVersion));
        }
    }

    private void UploadInputs(GpuCompositor comp)
    {
        (int Slot, IFrameFeed Feed)[] feeds;
        lock (_gate) feeds = [.. _feeds.Values];
        var live = new bool[GpuCompositor.MaxSlots];
        foreach (var (slot, feed) in feeds)
        {
            live[slot] = true;
            var last = feed.LastFrameTimestamp;
            var stale = last == 0 || Stopwatch.GetElapsedTime(last) > _options.StaleAfter;
            if (stale)
            {
                if (_uploaded[slot].Present || _uploaded[slot] == default)
                {
                    comp.SetInput(slot, null);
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
            _uploaded[slot] = (seq, cap, true);
        }
        for (var s = 0; s < GpuCompositor.MaxSlots; s++)
        {
            if (!live[s] && _uploaded[s] != default)
            {
                comp.SetInput(s, null);
                _uploaded[s] = default;
            }
        }
    }

    private static List<SlotLayer> ToLayers(Scene scene, Dictionary<InputRef, int> slots)
        => scene.Layers.Take(Layouts.MaxLayers).Select(l => new SlotLayer(
            slots.TryGetValue(l.Input, out var s) ? s : MissingSlot, l.Source, l.Dest, l.Adjust, l.Opacity, l.Border)).ToList();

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
