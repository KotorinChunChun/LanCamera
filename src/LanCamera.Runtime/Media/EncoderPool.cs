using System.Collections.Concurrent;
using System.Diagnostics;
using LanCamera.Core;
using LanCamera.Runtime.Native;

namespace LanCamera.Runtime.Media;

/// <summary>
/// Keeps pre-created (warm) H.264 encoders so a new subscription or a quality switch does not wait for
/// encoder creation (~1 s for the hardware MFT on the reference PC). Spares are created on a background
/// thread and replenished after every take. Only the encoder object is pooled: no frames are held.
/// </summary>
public sealed class EncoderPool : IDisposable
{
    private readonly ConcurrentDictionary<(int W, int H, int Fps), ConcurrentBag<H264Encoder>> _spares = new();
    private readonly ConcurrentDictionary<(int W, int H, int Fps), int> _creating = new();
    private readonly HashSet<(int W, int H, int Fps)> _wanted = [];
    private readonly object _gate = new();
    private volatile bool _disposed;

    public int SparesPerSize { get; init; } = 1;
    private int _thumbnailSpares;
    private int _smallEncoderIndex;
    public long Hits { get; private set; }
    public long Misses { get; private set; }
    public double LastCreateMs { get; private set; }

    /// <summary>Declares sizes that should always have a warm spare (e.g. the top two ladder levels).</summary>
    public void Warm(IEnumerable<QualityProfile> profiles, int inputCount = 1)
    {
        ArgumentNullException.ThrowIfNull(profiles);
        Volatile.Write(ref _thumbnailSpares, Math.Clamp(inputCount, 1, 2));
        lock (_gate)
            foreach (var q in profiles) _wanted.Add((q.Width, q.Height, q.Fps));
        foreach (var k in WantedSnapshot()) Replenish(k);
    }

    private (int W, int H, int Fps)[] WantedSnapshot()
    {
        lock (_gate) return [.. _wanted];
    }

    public H264Encoder Take(int width, int height, int fps, int bitrateKbps)
    {
        var k = (width, height, fps);
        H264Encoder? enc = null;
        if (_spares.TryGetValue(k, out var bag)) bag.TryTake(out enc);
        if (enc is not null)
        {
            Hits++;
            try { enc.SetBitrate(bitrateKbps); }
            catch (NativeMediaException) { enc.Dispose(); enc = null; }
        }
        if (enc is null)
        {
            Misses++;
            enc = Create(width, height, fps, bitrateKbps);
        }
        lock (_gate) _wanted.Add(k);
        Replenish(k);
        return enc;
    }

    // Independent low-rate streams often start together after a downshift.
    // Coprime GOP lengths spread periodic IDRs without delaying explicit requests.
    internal static int GopFrames(int width, int height, int fps, int index)
        => (width, height, fps) == (640, 360, 15) ? ((index & 1) == 0 ? 37 : 43) : fps * 2;

    private H264Encoder Create(int w, int h, int fps, int kbps)
    {
        var sw = Stopwatch.StartNew();
        var index = (w, h, fps) == (640, 360, 15) ? Interlocked.Increment(ref _smallEncoderIndex) : 0;
        var e = new H264Encoder(w, h, fps, kbps, GopFrames(w, h, fps, index));
        LastCreateMs = sw.Elapsed.TotalMilliseconds;
        return e;
    }

    private void Replenish((int W, int H, int Fps) k)
    {
        if (_disposed) return;
        var bag = _spares.GetOrAdd(k, _ => []);
        var target = k == (QualityProfile.Thumb.Width, QualityProfile.Thumb.Height, QualityProfile.Thumb.Fps)
            ? Math.Max(SparesPerSize, Volatile.Read(ref _thumbnailSpares)) : SparesPerSize;
        if (bag.Count >= target) return;
        if (_creating.AddOrUpdate(k, 1, (_, v) => v + 1) > 1)
        {
            _creating.AddOrUpdate(k, 0, (_, v) => v - 1);
            return;
        }
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                while (!_disposed && bag.Count < target)
                {
                    var q = QualityProfile.Ladder.FirstOrDefault(x => x.Width == k.W && x.Height == k.H);
                    bag.Add(Create(k.W, k.H, k.Fps, q?.BitrateKbps ?? 3000));
                }
            }
            catch (NativeMediaException ex)
            {
                RuntimeLog.Warn($"encoder warm-up {k.W}x{k.H} failed: {RuntimeLog.Describe(ex)}");
            }
            finally
            {
                _creating.AddOrUpdate(k, 0, (_, v) => v - 1);
                if (_disposed) DrainAll();
            }
        });
    }

    private void DrainAll()
    {
        foreach (var bag in _spares.Values)
            while (bag.TryTake(out var e)) e.Dispose();
    }

    public void Dispose()
    {
        _disposed = true;
        DrainAll();
    }
}
