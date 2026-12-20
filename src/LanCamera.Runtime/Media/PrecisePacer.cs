using System.Diagnostics;
using System.Runtime.InteropServices;

namespace LanCamera.Runtime.Media;

/// <summary>Fixed-rate pacing with a high-resolution waitable timer; skips missed ticks instead of bursting.</summary>
public sealed partial class PrecisePacer : IDisposable
{
    private const uint CreateWaitableTimerHighResolution = 0x00000002;
    private const uint TimerAllAccess = 0x1F0003;
    private readonly nint _timer;
    private readonly long _periodTicks;
    private long _next;
    private long _published;

    public void Published() => _published = Stopwatch.GetTimestamp();

    // Preserve the nominal timeline; only spread catch-up frames that would
    // otherwise overwrite the latest output before a consumer can run.
    internal static long Due(long scheduled, long published, long period)
        => Math.Max(scheduled, published + period / 4);

    public PrecisePacer(double fps)
    {
        _periodTicks = (long)(Stopwatch.Frequency / fps);
        _timer = CreateWaitableTimerExW(0, null, CreateWaitableTimerHighResolution, TimerAllAccess);
        _next = Stopwatch.GetTimestamp() + _periodTicks;
    }

    public long Skipped { get; private set; }

    /// <summary>Waits until the next tick. Returns false if cancelled.</summary>
    public bool Wait(CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return false;
        var now = Stopwatch.GetTimestamp();
        if (now > _next + _periodTicks)
        {
            // Fell behind by more than one period: realign, never burst.
            var missed = (now - _next) / _periodTicks;
            Skipped += missed;
            _next += missed * _periodTicks;
        }
        var target = Due(_next, _published, _periodTicks);
        var remaining = target - now;
        if (remaining > 0)
        {
            var hundredNs = remaining * 10_000_000 / Stopwatch.Frequency;
            if (_timer != 0)
            {
                long due = -hundredNs;
                if (SetWaitableTimerEx(_timer, ref due, 0, 0, 0, 0, 0))
                    _ = WaitForSingleObject(_timer, 1000);
            }
            else
            {
                Thread.Sleep(TimeSpan.FromTicks(hundredNs));
            }
            while (Stopwatch.GetTimestamp() < target) Thread.SpinWait(20);
        }
        _next += _periodTicks;
        return !ct.IsCancellationRequested;
    }

    public void Dispose()
    {
        if (_timer != 0) CloseHandle(_timer);
    }

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial nint CreateWaitableTimerExW(nint attributes, string? name, uint flags, uint access);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWaitableTimerEx(nint timer, ref long dueTime, int period, nint completion, nint arg, nint wakeContext, uint tolerableDelay);

    [LibraryImport("kernel32.dll")]
    private static partial uint WaitForSingleObject(nint handle, uint ms);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);
}

/// <summary>Rolling latency/interval statistics (milliseconds).</summary>
public sealed class RollingStats
{
    private readonly double[] _values;
    private int _count;
    private int _next;
    private readonly object _gate = new();

    public RollingStats(int capacity = 512) { _values = new double[capacity]; }

    public void Add(double v)
    {
        lock (_gate)
        {
            _values[_next] = v;
            _next = (_next + 1) % _values.Length;
            if (_count < _values.Length) _count++;
        }
    }

    public (double P50, double P95, double Max, int Count) Summary()
    {
        double[] copy;
        lock (_gate) copy = _values.Take(_count).ToArray();
        if (copy.Length == 0) return (double.NaN, double.NaN, double.NaN, 0);
        Array.Sort(copy);
        return (copy[copy.Length / 2], copy[Math.Min(copy.Length - 1, (int)(copy.Length * 0.95))], copy[^1], copy.Length);
    }
}
