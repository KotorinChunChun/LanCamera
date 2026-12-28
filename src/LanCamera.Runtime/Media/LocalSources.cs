using System.Diagnostics;
using LanCamera.Core;
using LanCamera.Runtime.Native;

namespace LanCamera.Runtime.Media;

/// <summary>Anything that provides the latest frame of an input (local capture, test pattern, decoded remote stream).</summary>
public interface IFrameFeed
{
    string Key { get; }
    /// <summary>Latest frame with a new reference (caller disposes), or null.</summary>
    VideoFrame? AcquireLatest();
    /// <summary>Stopwatch timestamp of the last frame arrival (0 = never).</summary>
    long LastFrameTimestamp { get; }
    long FrameCount { get; }
}

/// <summary>Keeps the latest frame of a source (single slot, newest wins).</summary>
public sealed class LatestFrameSlot : IDisposable
{
    private readonly object _gate = new();
    private VideoFrame? _frame;
    private long _last;
    private long _count;

    public long LastFrameTimestamp => Interlocked.Read(ref _last);
    public long FrameCount => Interlocked.Read(ref _count);

    public void Publish(VideoFrame borrowed)
    {
        var mine = borrowed.AddRef();
        VideoFrame? old;
        lock (_gate)
        {
            old = _frame;
            _frame = mine;
        }
        Interlocked.Exchange(ref _last, Stopwatch.GetTimestamp());
        Interlocked.Increment(ref _count);
        old?.Dispose();
    }

    public VideoFrame? Acquire()
    {
        lock (_gate) return _frame?.AddRef();
    }

    public void Clear()
    {
        VideoFrame? old;
        lock (_gate)
        {
            old = _frame;
            _frame = null;
        }
        Interlocked.Exchange(ref _last, 0);
        old?.Dispose();
    }

    public void Dispose() => Clear();
}

public enum LocalSourceStatus
{
    Idle,
    Starting,
    Running,
    InUse,
    AccessDenied,
    Removed,
    Failed,
}

/// <summary>
/// One local input (physical camera, selected screen or test generator), opened at most once and shared by the local
/// compositor and every network encoder (design 2: 提案3, imp 2 境界).
/// </summary>
public sealed class LocalSource : IFrameFeed, IDisposable
{
    private readonly object _gate = new();
    private readonly LatestFrameSlot _latest = new();
    private readonly Func<LocalSource, IDisposable> _open;
    private IDisposable? _backend;
    private int _users;

    internal LocalSource(LocalSourceDescriptor descriptor, string displayName, string? deviceId, Func<LocalSource, IDisposable> open)
    {
        Descriptor = descriptor;
        DisplayName = displayName;
        DeviceId = deviceId;
        _open = open;
    }

    public string Key => Descriptor.CameraKey;
    public LocalSourceDescriptor Descriptor { get; internal set; }
    public string DisplayName { get; }
    public string? DeviceId { get; }
    public LocalSourceStatus Status { get; internal set; } = LocalSourceStatus.Idle;
    public bool Present { get; internal set; } = true;
    /// <summary>有効 in the settings. Off: never opened.</summary>
    public bool Enabled { get => _enabled; internal set { lock (_gate) _enabled = value; } }
    private volatile bool _enabled = true;
    public bool Usable => Present && Enabled;
    public CaptureStatistics? CaptureStats { get { lock (_gate) return (_backend as CameraCapture)?.Stats(); } }
    internal int? Move(int axis, int step)
    {
        lock (_gate) return (_backend as CameraCapture)?.Move(axis, step);
    }
    public long LastFrameTimestamp => _latest.LastFrameTimestamp;
    public long FrameCount => _latest.FrameCount;

    /// <summary>Raised on the capture thread for every frame (borrowed; AddRef to keep).</summary>
    public event Action<LocalSource, VideoFrame>? FrameArrived;
    public event Action<LocalSource>? StatusChanged;

    public VideoFrame? AcquireLatest() => _latest.Acquire();

    /// <summary>Starts capturing if this is the first user. Returns a lease; dispose to release.</summary>
    public IDisposable Acquire()
    {
        lock (_gate)
        {
            if (!_enabled) throw new NativeMediaException($"camera {Key}", unchecked((int)0x80070005), "disabled");
            if (_users++ == 0)
            {
                Status = LocalSourceStatus.Starting;
                try
                {
                    _backend = _open(this);
                }
                catch
                {
                    _users = 0;
                    Status = LocalSourceStatus.Failed;
                    throw;
                }
            }
        }
        return new Lease(this);
    }

    public int Users
    {
        get { lock (_gate) return _users; }
    }

    internal void OnFrame(VideoFrame frame)
    {
        if (Status != LocalSourceStatus.Running)
        {
            Status = LocalSourceStatus.Running;
            StatusChanged?.Invoke(this);
        }
        _latest.Publish(frame);
        FrameArrived?.Invoke(this, frame);
    }

    internal void OnStatus(LocalSourceStatus status)
    {
        Status = status;
        if (status is LocalSourceStatus.Removed or LocalSourceStatus.Failed or LocalSourceStatus.InUse or LocalSourceStatus.AccessDenied)
            _latest.Clear(); // never keep showing the pre-failure image
        StatusChanged?.Invoke(this);
    }

    private void Release()
    {
        IDisposable? b = null;
        lock (_gate)
        {
            if (--_users == 0)
            {
                b = _backend;
                _backend = null;
                Status = LocalSourceStatus.Idle;
            }
        }
        b?.Dispose();
        if (b is not null)
        {
            _latest.Clear();
            StatusChanged?.Invoke(this);
        }
    }

    public void Dispose()
    {
        IDisposable? b;
        lock (_gate)
        {
            b = _backend;
            _backend = null;
            _users = 0;
        }
        b?.Dispose();
        _latest.Dispose();
    }

    private sealed class Lease(LocalSource owner) : IDisposable
    {
        private int _done;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0) owner.Release();
        }
    }
}

public sealed record TestSourceSpec(int Index, int Width, int Height, int Fps, ushort Tag, string Label);

/// <summary>Enumerates and owns the local sources of one node.</summary>
public sealed class LocalSourceManager : IDisposable
{
    private readonly object _gate = new();
    private readonly Dictionary<string, LocalSource> _sources = [];
    private readonly bool _testGeneratorsAllowed;
    private readonly HashSet<string> _allowedCameraKeys;
    private readonly HashSet<string> _disabledCameraKeys;
    private readonly ulong _originBase;

    public LocalSourceManager(bool testGeneratorsAllowed, IEnumerable<string> allowedCameraKeys, ulong originBase, IEnumerable<string>? disabledCameraKeys = null)
    {
        _testGeneratorsAllowed = testGeneratorsAllowed;
        _allowedCameraKeys = new HashSet<string>(allowedCameraKeys, StringComparer.Ordinal);
        _disabledCameraKeys = new HashSet<string>(disabledCameraKeys ?? [], StringComparer.Ordinal);
        _originBase = originBase;
    }

    public event Action? SourcesChanged;

    public bool TestGeneratorsAllowed => _testGeneratorsAllowed;

    /// <summary>Test profile: generators start with 配信 on (default) or, like real cameras, only when it was ticked.</summary>
    public bool TestSourcesAllowed { get; init; } = true;

    public IReadOnlyList<LocalSource> Sources
    {
        get { lock (_gate) return [.. _sources.Values.OrderBy(s => s.Key, StringComparer.Ordinal)]; }
    }

    public LocalSource? Find(string key)
    {
        lock (_gate) return _sources.GetValueOrDefault(key);
    }

    public SendDecision? Sendable(string key)
    {
        var s = Find(key);
        if (s is null || !s.Usable) return null;
        return SendPolicy.Evaluate(s.Descriptor, _testGeneratorsAllowed);
    }

    public void SetAllowed(string key, bool allowed)
    {
        lock (_gate)
        {
            if (allowed && !CameraKeys.IsScreenKey(key)) _allowedCameraKeys.Add(key); else _allowedCameraKeys.Remove(key);
            if (_sources.TryGetValue(key, out var s)) s.Descriptor = s.Descriptor with { ExplicitlyAllowed = allowed };
        }
        SourcesChanged?.Invoke();
    }

    public void SetEnabled(string key, bool enabled)
    {
        lock (_gate)
        {
            if (enabled) _disabledCameraKeys.Remove(key); else _disabledCameraKeys.Add(key);
            if (_sources.TryGetValue(key, out var s)) s.Enabled = enabled;
        }
        SourcesChanged?.Invoke();
    }

    public IReadOnlyCollection<string> AllowedKeys
    {
        get { lock (_gate) return [.. _allowedCameraKeys]; }
    }

    /// <summary>
    /// Re-enumerates physical cameras. Only PHYSICAL devices become sources; LanCamera's own virtual camera,
    /// other virtual and redirected cameras are never listed as inputs. A camera that disappears is marked
    /// absent (never replaced by another camera with the same name).
    /// </summary>
    public void RefreshCameras(bool includePhysical = true)
    {
        var devices = includePhysical ? CaptureDevices.Enumerate() : [];
        var changed = false;
        lock (_gate)
        {
            var seen = new HashSet<string>();
            foreach (var d in devices.Where(d => d.Kind == CameraKind.Physical && !string.IsNullOrEmpty(d.HardwareKey)))
            {
                var key = CameraKeys.ForPhysical(d.HardwareKey);
                seen.Add(key);
                if (_sources.TryGetValue(key, out var existing))
                {
                    if (!existing.Present) { existing.Present = true; changed = true; }
                    continue;
                }
                var desc = new LocalSourceDescriptor(key, InputOrigin.PhysicalCamera, d.Kind, d.HardwareKey, _allowedCameraKeys.Contains(key));
                var deviceId = d.Id;
                var origin = _originBase + (ulong)(_sources.Count + 1);
                _sources[key] = new LocalSource(desc, d.Name, deviceId, src => OpenCamera(src, deviceId, origin)) { Enabled = !_disabledCameraKeys.Contains(key) };
                changed = true;
            }
            foreach (var s in _sources.Values.Where(s => s.Descriptor.Origin == InputOrigin.PhysicalCamera && !seen.Contains(s.Key) && s.Present))
            {
                s.Present = false;
                changed = true;
            }
        }
        if (changed) SourcesChanged?.Invoke();
    }

    public LocalSource AddTestSource(TestSourceSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        if (!_testGeneratorsAllowed) throw new InvalidOperationException("test generators are disabled in this profile");
        var key = CameraKeys.ForTest(spec.Index);
        LocalSource s;
        lock (_gate)
        {
            if (_sources.TryGetValue(key, out var existing)) return existing;
            var desc = new LocalSourceDescriptor(key, InputOrigin.TestGenerator, CameraKind.Unknown, "", TestSourcesAllowed || _allowedCameraKeys.Contains(key));
            var origin = _originBase + 0x1000 + (ulong)spec.Index;
            s = new LocalSource(desc, spec.Label, null, src => OpenTest(src, spec, origin)) { Enabled = !_disabledCameraKeys.Contains(key) };
            _sources[key] = s;
        }
        SourcesChanged?.Invoke();
        return s;
    }

    internal void AddScreen(LocalSource source)
    {
        lock (_gate)
        {
            if (_sources.Values.Any(s => s.Descriptor.Origin == InputOrigin.ScreenCapture))
                throw new InvalidOperationException("画面共有は既に開始されています。");
            _sources.Add(source.Key, source);
        }
        SourcesChanged?.Invoke();
    }

    internal void RemoveScreen(LocalSource source)
    {
        lock (_gate)
        {
            source.Enabled = false;
            _sources.Remove(source.Key);
        }
        SourcesChanged?.Invoke();
    }

    // Format index -1: the native capture makes the automatic format choice (ChooseFormat in cap_device_classify.h,
    // the single decision point) and reports candidates, chosen format and reason through CaptureStats.
    private static CameraCapture OpenCamera(LocalSource src, string deviceId, ulong origin)
    {
        var cap = new CameraCapture(deviceId, -1, origin);
        cap.FrameArrived += f => src.OnFrame(f);
        cap.StateChanged += (st, _) => src.OnStatus(st switch
        {
            CaptureState.Running => LocalSourceStatus.Running,
            CaptureState.InUse => LocalSourceStatus.InUse,
            CaptureState.AccessDenied => LocalSourceStatus.AccessDenied,
            CaptureState.Removed => LocalSourceStatus.Removed,
            CaptureState.Starting => LocalSourceStatus.Starting,
            CaptureState.Stopped => LocalSourceStatus.Idle,
            _ => LocalSourceStatus.Failed,
        });
        return cap;
    }

    private static TestPatternGenerator OpenTest(LocalSource src, TestSourceSpec spec, ulong origin)
    {
        var gen = new TestPatternGenerator(spec.Width, spec.Height, spec.Fps, spec.Tag, origin, spec.Label, startThread: false);
        gen.FrameArrived += f => src.OnFrame(f);
        gen.Start();
        return gen;
    }

    public void Dispose()
    {
        List<LocalSource> all;
        lock (_gate)
        {
            all = [.. _sources.Values];
            _sources.Clear();
        }
        foreach (var s in all) s.Dispose();
    }
}

public static class LocalSourceStatusText
{
    /// <summary>Japanese UI text shared by the desktop app and the phone page.</summary>
    public static string Ja(LocalSourceStatus s) => s switch
    {
        LocalSourceStatus.Running => "取得中",
        LocalSourceStatus.Starting => "開始中",
        LocalSourceStatus.InUse => "他のアプリが使用中",
        LocalSourceStatus.AccessDenied => "カメラへのアクセスが拒否",
        LocalSourceStatus.Removed => "取り外し",
        LocalSourceStatus.Failed => "エラー（再試行中）",
        _ => "未使用",
    };
}
