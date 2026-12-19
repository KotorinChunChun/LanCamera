namespace LanCamera.Transport;

/// <summary>
/// Loss-based bitrate adaptation (pure functions). The reported loss is raw (before NACK repair), so random loss
/// on Wi-Fi that retransmission repairs is not treated as congestion: decrease only above 10 %, increase below 2 %,
/// hold in between (hysteresis band). Reports are expected every ~250 ms.
/// </summary>
public static class BitrateController
{
    public const int MinKbps = 300;
    public const double DecreaseLossThreshold = 0.10;
    public const double IncreaseLossThreshold = 0.02;

    /// <summary>Returns the recommended bitrate (kbit/s) after one receiver report.</summary>
    public static int Next(int currentKbps, ReceiverReport report, int maxKbps)
    {
        ArgumentNullException.ThrowIfNull(report);
        var max = Math.Max(MinKbps, maxKbps);
        var current = Math.Clamp(currentKbps, MinKbps, max);
        var loss = report.FractionLost;
        double next = current;
        if (loss > DecreaseLossThreshold)
        {
            next = current * Math.Clamp(1 - (0.5 * loss), 0.5, 0.9);
            // If the receiver measurably gets less than we send, the path is congested: go below what it receives.
            var receivedKbps = report.ReceivedBitrateBps / 1000.0;
            if (receivedKbps > 0 && receivedKbps < current * 0.85)
            {
                next = Math.Min(next, receivedKbps * 0.95);
            }
        }
        else if (loss < IncreaseLossThreshold && report.Jitter < TimeSpan.FromMilliseconds(30))
        {
            next = Math.Max(current * 1.06, current + 20);
        }
        return (int)Math.Clamp(Math.Round(next), MinKbps, max);
    }

    /// <summary>
    /// Stateful variant: like <see cref="Next(int, ReceiverReport, int)"/>, but increases only after
    /// <paramref name="state"/> has seen 4 consecutive clean reports and 2 s have passed since the last decrease,
    /// which prevents oscillation around the capacity.
    /// </summary>
    public static BitrateState Next(BitrateState state, ReceiverReport report, int maxKbps, TimeSpan now)
    {
        ArgumentNullException.ThrowIfNull(report);
        var proposed = Next(state.CurrentKbps, report, maxKbps);
        if (proposed < state.CurrentKbps)
        {
            return new BitrateState(proposed, 0, now);
        }
        if (report.FractionLost >= IncreaseLossThreshold)
        {
            return state with { CurrentKbps = Math.Min(state.CurrentKbps, Math.Max(MinKbps, maxKbps)), CleanReports = 0 };
        }
        var clean = state.CleanReports + 1;
        if (proposed > state.CurrentKbps && (clean < 4 || now - state.LastDecrease < TimeSpan.FromSeconds(2)))
        {
            return state with { CleanReports = clean };
        }
        return new BitrateState(proposed, proposed > state.CurrentKbps ? 0 : clean, state.LastDecrease);
    }
}

public readonly record struct BitrateState(int CurrentKbps, int CleanReports, TimeSpan LastDecrease)
{
    public static BitrateState Start(int kbps) => new(kbps, 0, TimeSpan.MinValue / 2);
}
