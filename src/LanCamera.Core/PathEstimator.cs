namespace LanCamera.Core;

/// <summary>
/// Receiver-side estimate of how much one peer's path can carry (elapsed time per sample). Sender-side bitrate
/// control alone cannot leave a congested path when even the floor bitrate plus keyframes exceed it, so the receiver
/// also lowers the requested resolution: on sustained heavy loss the cap drops below what actually arrived, and it is
/// relaxed slowly after a clean period (hysteresis against oscillation).
/// </summary>
public sealed class PathEstimator
{
    public const int FloorKbps = 400;
    public const double CongestedLoss = 0.15; // random loss (Wi-Fi) and reordering stay below; NACK repairs them
    public const double SevereLoss = 0.30;
    public static readonly TimeSpan HoldAfterDecrease = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan CleanBeforeIncrease = TimeSpan.FromSeconds(8);

    private TimeSpan _lossy;
    private TimeSpan _recoveryDelay;
    private readonly TimeSpan _stagger;

    public PathEstimator(int staggerMilliseconds = 0)
    {
        _stagger = TimeSpan.FromMilliseconds(Math.Clamp(staggerMilliseconds, 0, 5000));
    }
    private TimeSpan _clean;
    private TimeSpan _sinceDecrease = TimeSpan.MaxValue;

    /// <summary>Current cap in kbit/s, or null when the path is not known to be limiting.</summary>
    public int? CapKbps { get; private set; }

    /// <summary>Feeds one interval; returns true when <see cref="CapKbps"/> changed.</summary>
    public bool Update(TimeSpan elapsed, double receivedKbps, double lossFraction, int budgetKbps,
        bool unrepairedVideoLoss = false, bool queueGrowing = false, bool slowTrain = false)
    {
        if (elapsed <= TimeSpan.Zero || !double.IsFinite(receivedKbps) || receivedKbps <= 0) return false;
        if (_sinceDecrease != TimeSpan.MaxValue) _sinceDecrease += elapsed;
        var before = CapKbps;
        if (lossFraction >= CongestedLoss || unrepairedVideoLoss || queueGrowing)
        {
            _clean = TimeSpan.Zero;
            _lossy += elapsed;
            var urgent = queueGrowing || unrepairedVideoLoss;
            var holding = _sinceDecrease < (urgent ? TimeSpan.FromSeconds(1.5) : HoldAfterDecrease);
            if (!holding && (urgent || lossFraction >= SevereLoss || _lossy >= TimeSpan.FromSeconds(2)))
            {
                // At very high loss, the sample can include a short pre-congestion
                // burst. Leave room for concurrent IDRs during resynchronisation.
                var margin = lossFraction >= 0.60 ? 0.55 : queueGrowing ? 0.70 : 0.8;
                var target = (int)Math.Max(FloorKbps, receivedKbps * margin);
                // A failed upshift should not force another resolution change and large IDR every few seconds.
                if (urgent || lossFraction >= SevereLoss)
                {
                    var repeated = _sinceDecrease < TimeSpan.FromSeconds(45);
                    var low = target < QualityProfile.P720.BitrateKbps;
                    // The first clean interval may simply mean the reduced streams now fit.
                    // Avoid simultaneous IDRs from different receivers on the same bottleneck.
                    var seconds = target == FloorKbps ? 8 : repeated && low ? 36 :
                        low && (slowTrain || lossFraction >= SevereLoss) ? 20 : low && urgent ? 15 : 8;
                    _recoveryDelay = TimeSpan.FromSeconds(seconds) + _stagger;
                }
                if (CapKbps is null || target < CapKbps) CapKbps = target;
                else CapKbps = Math.Max(FloorKbps, (int)(CapKbps.Value * 0.8));
                _sinceDecrease = TimeSpan.Zero;
                _lossy = TimeSpan.Zero;
            }
        }
        else
        {
            _lossy = TimeSpan.Zero;
            _clean += elapsed; // anything below CongestedLoss counts: raw loss includes reordering and NACK-repaired gaps
            // Far below the budget (e.g. after a deep cut) the cap recovers faster.
            var far = CapKbps is { } c0 && c0 < budgetKbps / 4;
            if (CapKbps is { } cap && _clean >= _recoveryDelay && _clean >= (far ? CleanBeforeIncrease / 2 : CleanBeforeIncrease))
            {
                _clean = TimeSpan.Zero;
                _recoveryDelay = TimeSpan.Zero;
                var next = (int)(cap * (far ? 1.5 : 1.25));
                CapKbps = next >= budgetKbps ? null : next;
            }
        }
        return before != CapKbps;
    }
}

/// <summary>
/// Places the capture times of one received stream on this PC's clock (both count from the boot of their PC).
/// While the offset is unknown (older peers) the fastest frame so far counts as having had no delay, so the
/// latency shown is a lower bound instead of the difference between two uptimes.
/// </summary>
public sealed class CaptureClock
{
    private long _shift = long.MaxValue;
    private long _last = long.MinValue;

    public long ToLocal(long capture100ns, long now100ns, long? remoteOffset100ns)
    {
        long local;
        if (remoteOffset100ns is { } offset) local = capture100ns - offset;
        else
        {
            _shift = Math.Min(_shift, now100ns - capture100ns);
            local = capture100ns + _shift;
        }
        local = Math.Min(local, now100ns);
        // The offset is refined while the stream runs; frame times still only go forward.
        _last = local > _last ? local : _last + 1;
        return _last;
    }
}

/// <summary>Excess transit time relative to this stream's best observation. Clocks need no common epoch. Counted from the
/// moment of sending: work before that (a new encoder starting, an old picture in a mix) is no queue on the path.</summary>
public sealed class TransitTrend
{
    private readonly object _gate = new();
    private double _minimum = double.PositiveInfinity;
    private double _lastArrival;
    private int _slow, _seen;

    public void Record(long sent100ns, long arrival100ns)
    {
        if (sent100ns <= 0) return;
        var arrival = arrival100ns / 10000d;
        var transit = arrival - sent100ns / 10000d;
        lock (_gate)
        {
            // Forget a stale clock offset after suspension and allow slow clock drift.
            if (arrival - _lastArrival > 3000) { _minimum = transit; _seen = _slow = 0; }
            _minimum = Math.Min(transit, _minimum + Math.Max(0, arrival - _lastArrival) * 0.001);
            _lastArrival = arrival;
            _seen++;
            if (transit - _minimum > 85) _slow++;
        }
    }

    public bool Sample()
    {
        lock (_gate)
        {
            var delayed = _slow >= 3 && _slow * 2 >= _seen;
            _slow = _seen = 0;
            return delayed;
        }
    }
}
