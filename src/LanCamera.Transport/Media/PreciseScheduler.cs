using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace LanCamera.Transport;

/// <summary>
/// A dedicated thread that runs timed actions with ~1 ms precision (high-resolution waitable timer) and
/// calls registered tickers periodically. Used for send pacing, impairment delays and feedback timers.
/// </summary>
internal sealed partial class PreciseScheduler : IDisposable
{
    private readonly object _gate = new();
    private readonly PriorityQueue<Action, (long Due, long Order)> _queue = new();
    private long _order;
    private readonly List<Action<long>> _tickers = [];
    private readonly AutoResetEvent _wake = new(false);
    private readonly Thread _thread;
    private readonly long _tickInterval;
    private readonly SafeWaitHandle? _timer;
    private readonly TimerWaitHandle? _timerWait;
    private Action<long>[] _tickerSnapshot = [];
    private long _nextTick;
    private volatile bool _stopping;

    public PreciseScheduler(string name, TimeSpan tickInterval)
    {
        _tickInterval = (long)(tickInterval.TotalSeconds * Stopwatch.Frequency);
        var handle = CreateWaitableTimerExW(IntPtr.Zero, IntPtr.Zero, CreateWaitableTimerHighResolution, TimerAllAccess);
        if (!handle.IsInvalid)
        {
            _timer = handle;
            _timerWait = new TimerWaitHandle(handle);
        }
        else
        {
            handle.Dispose();
        }
        _nextTick = Stopwatch.GetTimestamp() + _tickInterval;
        _thread = new Thread(Run) { IsBackground = true, Name = name, Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    public event Action<Exception>? Error;

    public void Schedule(long dueTimestamp, Action action)
    {
        if (_stopping)
        {
            return;
        }
        bool wake;
        lock (_gate)
        {
            // The order tiebreak keeps items with equal due times FIFO (PriorityQueue alone is not stable).
            wake = !_queue.TryPeek(out _, out var head) || dueTimestamp < head.Due;
            _queue.Enqueue(action, (dueTimestamp, _order++));
        }
        if (wake)
        {
            try
            {
                _wake.Set();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    public void AddTicker(Action<long> ticker)
    {
        lock (_gate)
        {
            _tickers.Add(ticker);
            _tickerSnapshot = [.. _tickers];
        }
    }

    public void RemoveTicker(Action<long> ticker)
    {
        lock (_gate)
        {
            _tickers.Remove(ticker);
            _tickerSnapshot = [.. _tickers];
        }
    }

    public void Dispose()
    {
        _stopping = true;
        _wake.Set();
        if (Thread.CurrentThread != _thread)
        {
            _thread.Join(TimeSpan.FromSeconds(2));
        }
        _timerWait?.Dispose();
        _timer?.Dispose();
        _wake.Dispose();
    }

    private void Run()
    {
        var handles = _timerWait is null ? null : new WaitHandle[] { _wake, _timerWait };
        while (!_stopping)
        {
            var now = Stopwatch.GetTimestamp();
            while (true)
            {
                Action? action = null;
                lock (_gate)
                {
                    if (_queue.TryPeek(out _, out var due) && due.Due <= now)
                    {
                        action = _queue.Dequeue();
                    }
                }
                if (action is null)
                {
                    break;
                }
                Invoke(action);
            }

            if (now >= _nextTick)
            {
                foreach (var ticker in Volatile.Read(ref _tickerSnapshot))
                {
                    try
                    {
                        ticker(now);
                    }
                    catch (Exception ex)
                    {
                        Error?.Invoke(ex);
                    }
                }
                _nextTick = now + _tickInterval;
            }

            long nextDue;
            lock (_gate)
            {
                nextDue = _queue.TryPeek(out _, out var due) ? Math.Min(due.Due, _nextTick) : _nextTick;
            }
            var waitTicks = nextDue - Stopwatch.GetTimestamp();
            if (waitTicks <= 0)
            {
                continue;
            }
            if (handles is not null)
            {
                // Relative due time in 100 ns units (negative = relative).
                var relative = -Math.Max(1, waitTicks * 10_000_000 / Stopwatch.Frequency);
                if (SetWaitableTimer(_timer!, in relative, 0, IntPtr.Zero, IntPtr.Zero, false))
                {
                    WaitHandle.WaitAny(handles);
                    continue;
                }
            }
            var ms = (int)Math.Max(1, waitTicks * 1000 / Stopwatch.Frequency);
            _wake.WaitOne(ms);
        }
    }

    private void Invoke(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            Error?.Invoke(ex);
        }
    }

    private const uint CreateWaitableTimerHighResolution = 0x00000002;
    private const uint TimerAllAccess = 0x1F0003;

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial SafeWaitHandle CreateWaitableTimerExW(IntPtr attributes, IntPtr name, uint flags, uint desiredAccess);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWaitableTimer(SafeWaitHandle timer, in long dueTime, int period, IntPtr completionRoutine, IntPtr argument, [MarshalAs(UnmanagedType.Bool)] bool resume);

    private sealed class TimerWaitHandle : WaitHandle
    {
        public TimerWaitHandle(SafeWaitHandle handle)
        {
            // The owning scheduler disposes the native handle.
            SafeWaitHandle = new SafeWaitHandle(handle.DangerousGetHandle(), ownsHandle: false);
        }
    }
}
