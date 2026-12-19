using System.Net;

namespace LanCamera.Core;

public enum PathKind
{
    Loopback,
    WiFiInfrastructure,   // both sides Wi-Fi via access point
    WiredWirelessMixed,   // one side wired LAN, other Wi-Fi
    Wired,                // both wired
    WiFiDirect,
    Unknown,
}

public enum LocalLinkType
{
    Loopback,
    Ethernet,
    WiFi,
    WiFiDirect,
    Virtual,
    Other,
}

/// <summary>A local interface as seen by the path selector (OS enumeration is done elsewhere).</summary>
public sealed record LocalInterface(string Id, string Name, LocalLinkType Type, IReadOnlyList<IPAddress> Addresses, bool IsUp, bool CarriesDefaultRoute);

public sealed record PathCandidate(string Id, PathKind Kind, IPEndPoint Remote, string LocalInterfaceId)
{
    /// <summary>True if using this path would take the interface that carries the meeting (default route) away, e.g. a Wi-Fi Direct group on an adapter without concurrent mode.</summary>
    public bool BreaksMeetingUplink { get; init; }
    public bool Authenticated { get; init; }
}

public sealed record PathMetrics(
    double RttMs,
    double JitterMs,
    double LossRate,
    double AvailableKbps,
    double? FirstFrameMs,
    DateTimeOffset MeasuredAt)
{
    public static PathMetrics Unknown(DateTimeOffset at) => new(double.NaN, double.NaN, double.NaN, double.NaN, null, at);
}

public sealed record PathDecision(PathCandidate? Selected, string Reason, IReadOnlyList<(PathCandidate Candidate, double Score, string? Excluded)> Ranking);

/// <summary>
/// Chooses among authenticated paths to one peer. Rules (design 4, imp P4):
///  * Unauthenticated paths and paths that would break the meeting uplink are excluded.
///  * Score = quality from RTT, jitter, loss and bandwidth (bandwidth must cover the required bitrate).
///  * While streaming on a stable path, switch only if another path is better by a clear margin
///    for a sustained period (hysteresis + dwell) or the current path failed.
/// Pure logic: metrics are supplied by the transport or by tests (simulated Wi-Fi / mixed / Wi-Fi Direct).
/// </summary>
public sealed class PathSelector
{
    private readonly TimeProvider _time;
    private PathCandidate? _current;
    private string? _challenger;
    private long _challengerSince;

    public PathSelector(TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
    }

    public double RequiredKbps { get; set; } = 6000;
    public double SwitchMargin { get; set; } = 0.2;          // challenger must score 20 % higher
    public TimeSpan Dwell { get; set; } = TimeSpan.FromSeconds(5);
    public double FailLossRate { get; set; } = 0.3;

    public PathCandidate? Current => _current;

    public static double Score(PathMetrics m, double requiredKbps)
    {
        ArgumentNullException.ThrowIfNull(m);
        if (double.IsNaN(m.RttMs)) return 0.05; // unmeasured: usable but least preferred
        var rtt = 1.0 / (1.0 + Math.Max(0, m.RttMs) / 20.0);
        var jitter = 1.0 / (1.0 + Math.Max(0, double.IsNaN(m.JitterMs) ? 5 : m.JitterMs) / 10.0);
        var loss = Math.Max(0, 1.0 - (double.IsNaN(m.LossRate) ? 0 : m.LossRate) * 10.0);
        var bw = double.IsNaN(m.AvailableKbps) ? 0.7 : Math.Clamp(m.AvailableKbps / Math.Max(1, requiredKbps), 0, 1.5) / 1.5;
        var first = m.FirstFrameMs is { } f ? 1.0 / (1.0 + f / 1000.0) : 0.8;
        return (0.25 * rtt + 0.2 * jitter + 0.3 * loss + 0.2 * bw + 0.05 * first);
    }

    public PathDecision Evaluate(IReadOnlyList<(PathCandidate Candidate, PathMetrics Metrics)> candidates)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        var ranking = new List<(PathCandidate, double, string?)>();
        foreach (var (c, m) in candidates)
        {
            string? excluded = null;
            if (!c.Authenticated) excluded = "unauthenticated";
            else if (c.BreaksMeetingUplink) excluded = "breaks-meeting-uplink";
            else if (!double.IsNaN(m.LossRate) && m.LossRate >= FailLossRate) excluded = "failing";
            else if (!double.IsNaN(m.AvailableKbps) && m.AvailableKbps < RequiredKbps * 0.5) excluded = "insufficient-bandwidth";
            ranking.Add((c, excluded is null ? Score(m, RequiredKbps) : 0, excluded));
        }
        ranking.Sort((a, b) => b.Item2.CompareTo(a.Item2));
        var usable = ranking.Where(r => r.Item3 is null).ToList();
        if (usable.Count == 0)
        {
            _current = null;
            _challenger = null;
            return new(null, "no-usable-path", ranking);
        }
        var best = usable[0];
        var currentEntry = _current is null ? default : usable.FirstOrDefault(r => r.Item1.Id == _current.Id);
        if (_current is null || currentEntry.Item1 is null)
        {
            var reason = _current is null ? "initial" : "current-failed";
            _current = best.Item1;
            _challenger = null;
            return new(_current, reason, ranking);
        }
        if (best.Item1.Id == _current.Id || best.Item2 < currentEntry.Item2 * (1 + SwitchMargin))
        {
            _challenger = null;
            return new(_current, "keep", ranking);
        }
        var now = _time.GetTimestamp();
        if (_challenger != best.Item1.Id)
        {
            _challenger = best.Item1.Id;
            _challengerSince = now;
            return new(_current, "challenger-pending", ranking);
        }
        if (_time.GetElapsedTime(_challengerSince, now) < Dwell) return new(_current, "challenger-pending", ranking);
        _current = best.Item1;
        _challenger = null;
        return new(_current, "switched-better", ranking);
    }

    /// <summary>Path kind from the two link types (remote type comes from the peer's authenticated hello).</summary>
    public static PathKind Classify(LocalLinkType local, LocalLinkType remote)
    {
        if (local == LocalLinkType.Loopback || remote == LocalLinkType.Loopback) return PathKind.Loopback;
        if (local == LocalLinkType.WiFiDirect || remote == LocalLinkType.WiFiDirect) return PathKind.WiFiDirect;
        if (local == LocalLinkType.WiFi && remote == LocalLinkType.WiFi) return PathKind.WiFiInfrastructure;
        if ((local == LocalLinkType.WiFi && remote == LocalLinkType.Ethernet) || (local == LocalLinkType.Ethernet && remote == LocalLinkType.WiFi)) return PathKind.WiredWirelessMixed;
        if (local == LocalLinkType.Ethernet && remote == LocalLinkType.Ethernet) return PathKind.Wired;
        return PathKind.Unknown;
    }
}
