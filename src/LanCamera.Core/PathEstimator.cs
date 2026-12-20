namespace LanCamera.Core;

/// <summary>
/// Receiver-side estimate of how much one peer's path can carry (pure, driven once per second). Sender-side bitrate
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

    private int _lossySeconds;
    private TimeSpan _clean;
    private TimeSpan _sinceDecrease = TimeSpan.MaxValue;

    /// <summary>Current cap in kbit/s, or null when the path is not known to be limiting.</summary>
    public int? CapKbps { get; private set; }

    /// <summary>Feeds one interval; returns true when <see cref="CapKbps"/> changed.</summary>
    public bool Update(TimeSpan elapsed, double receivedKbps, double lossFraction, int budgetKbps, bool unrepairedVideoLoss = false)
    {
        if (_sinceDecrease != TimeSpan.MaxValue) _sinceDecrease += elapsed;
        var before = CapKbps;
        if (lossFraction >= CongestedLoss || unrepairedVideoLoss)
        {
            _clean = TimeSpan.Zero;
            _lossySeconds++;
            var holding = _sinceDecrease < HoldAfterDecrease;
            if (!holding && (unrepairedVideoLoss || lossFraction >= SevereLoss || _lossySeconds >= 2) && receivedKbps > 0)
            {
                var target = (int)Math.Max(FloorKbps, receivedKbps * 0.8);
                if (CapKbps is null || target < CapKbps) CapKbps = target;
                else CapKbps = Math.Max(FloorKbps, (int)(CapKbps.Value * 0.8));
                _sinceDecrease = TimeSpan.Zero;
                _lossySeconds = 0;
            }
        }
        else
        {
            _lossySeconds = 0;
            _clean += elapsed; // anything below CongestedLoss counts: raw loss includes reordering and NACK-repaired gaps
            // Far below the budget (e.g. after a deep cut) the cap recovers faster.
            var far = CapKbps is { } c0 && c0 < budgetKbps / 4;
            if (CapKbps is { } cap && _clean >= (far ? CleanBeforeIncrease / 2 : CleanBeforeIncrease))
            {
                _clean = TimeSpan.Zero;
                var next = (int)(cap * (far ? 1.5 : 1.25));
                CapKbps = next >= budgetKbps ? null : next;
            }
        }
        return before != CapKbps;
    }
}
