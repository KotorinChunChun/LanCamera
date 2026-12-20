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
public sealed record LocalInterface(string Id, string Name, LocalLinkType Type, IReadOnlyList<IPAddress> Addresses, bool IsUp, bool CarriesDefaultRoute)
{
    /// <summary>Prefix length of each entry of <see cref="Addresses"/> (same order); empty when unknown.</summary>
    public IReadOnlyList<int> PrefixLengths { get; init; } = [];

    /// <summary>True if <paramref name="remote"/> is on one of this interface's subnets (no router in between).</summary>
    public bool OnSubnet(IPAddress remote)
    {
        ArgumentNullException.ThrowIfNull(remote);
        for (var i = 0; i < Addresses.Count && i < PrefixLengths.Count; i++)
            if (SameSubnet(Addresses[i], PrefixLengths[i], remote)) return true;
        return false;
    }

    public static bool SameSubnet(IPAddress local, int prefixLength, IPAddress remote)
    {
        ArgumentNullException.ThrowIfNull(local);
        ArgumentNullException.ThrowIfNull(remote);
        if (local.AddressFamily != remote.AddressFamily) return false;
        var a = local.GetAddressBytes();
        var b = remote.GetAddressBytes();
        if (prefixLength <= 0 || prefixLength > a.Length * 8) return false;
        var full = prefixLength / 8;
        for (var i = 0; i < full; i++) if (a[i] != b[i]) return false;
        var rest = prefixLength % 8;
        if (rest == 0) return true;
        var mask = (byte)(0xFF << (8 - rest));
        return (a[full] & mask) == (b[full] & mask);
    }
}

/// <summary>Whether a Wi-Fi adapter can keep its access-point connection while it also runs a Wi-Fi Direct group.</summary>
public enum DirectCapability
{
    Unknown,
    Concurrent,
    Exclusive,
}

/// <summary>Where a peer endpoint came from. Every source feeds the same peer link; the source itself does not rank.</summary>
public enum EndpointSource
{
    Known,       // saved from an earlier successful connection
    Learned,     // announced by the peer in its authenticated hello
    Discovery,   // LAN announcement of a trusted peer
    Manual,      // entered by the user
    Broker,      // signed connect hint delivered by the optional broker
}

/// <summary>
/// One endpoint of a trusted peer before connecting: only what is knowable without talking to the peer — the kind of
/// the local interface the OS would route through, whether the address is on that interface's subnet, and what this
/// endpoint did earlier (measured RTT/loss while it was active, consecutive failures, last successful).
/// </summary>
public sealed record ConnectCandidate(IPEndPoint Remote, LocalLinkType LocalLink, bool SameSubnet, EndpointSource Source, int Order)
{
    public bool Routable { get; init; } = true;
    public bool LastSuccessful { get; init; }
    public int ConsecutiveFailures { get; init; }
    public PathMetrics? History { get; init; }
    public bool BreaksMeetingUplink { get; init; }
}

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
///    for a sustained period (hysteresis + dwell) or the current path failed, and never sooner than
///    <see cref="MinSwitchInterval"/> after the previous change (anti-flap; a failed path is still replaced at once).
///  * Before connecting, <see cref="RankForConnect"/> orders a peer's endpoints from what is knowable without traffic.
/// Pure logic: metrics are supplied by the transport or by tests (simulated Wi-Fi / mixed / Wi-Fi Direct).
/// </summary>
public sealed class PathSelector
{
    private readonly TimeProvider _time;
    private PathCandidate? _current;
    private string? _challenger;
    private long _challengerSince;
    private long _lastChange;

    public PathSelector(TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
    }

    public double RequiredKbps { get; set; } = 6000;
    public double SwitchMargin { get; set; } = 0.2;          // challenger must score 20 % higher
    public TimeSpan Dwell { get; set; } = TimeSpan.FromSeconds(5);
    public double FailLossRate { get; set; } = 0.3;

    /// <summary>Anti-flap: after any change of the selected path, a merely better path is not taken for this long
    /// (a failed current path is still replaced at once).</summary>
    public TimeSpan MinSwitchInterval { get; set; } = TimeSpan.FromSeconds(20);

    public PathCandidate? Current => _current;

    // ------------------------------------------------------------------ before connecting

    /// <summary>Prior quality of a path by the local interface it leaves through (higher is better).</summary>
    public static double LinkPrior(LocalLinkType t) => t switch
    {
        LocalLinkType.Loopback => 1.0,
        LocalLinkType.Ethernet => 0.8,
        LocalLinkType.WiFiDirect => 0.65, // no access point in between; only offered when the meeting line is kept
        LocalLinkType.WiFi => 0.6,
        LocalLinkType.Other => 0.4,
        _ => 0.25,                         // VPN, Hyper-V and other virtual adapters: last
    };

    /// <summary>Bonus of the endpoint that connected last time. Smaller than any gap between link kinds, so a proven
    /// Wi-Fi endpoint never hides a wired one, but it decides between otherwise equal endpoints.</summary>
    public const double LastSuccessBonus = 0.04;
    public const double SameSubnetBonus = 0.1;
    public const double FailurePenalty = 0.15;

    /// <summary>
    /// Order in which to try the endpoints of one peer. Score = link prior (+ same subnet), blended half and half with
    /// the measured quality when this endpoint was active before, minus a penalty per consecutive failure (at most
    /// three), plus a small bonus for the last successful endpoint; endpoints without a local route go last. Ties keep
    /// last-successful first, then <see cref="ConnectCandidate.Order"/>. Endpoints that would take the meeting PC off
    /// its company network are excluded and listed with the reason.
    /// </summary>
    public static IReadOnlyList<(ConnectCandidate Candidate, double Score, string? Excluded)> RankForConnect(IReadOnlyList<ConnectCandidate> candidates, double requiredKbps = 6000)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        var list = new List<(ConnectCandidate, double, string?)>(candidates.Count);
        foreach (var c in candidates)
        {
            if (c.BreaksMeetingUplink)
            {
                list.Add((c, double.NegativeInfinity, "breaks-meeting-uplink"));
                continue;
            }
            var s = LinkPrior(c.LocalLink) + (c.SameSubnet ? SameSubnetBonus : 0);
            if (c.History is { } h && !double.IsNaN(h.RttMs)) s = 0.5 * s + 0.5 * Score(h, requiredKbps);
            s -= FailurePenalty * Math.Min(3, c.ConsecutiveFailures);
            if (c.LastSuccessful) s += LastSuccessBonus;
            if (!c.Routable) s -= 2;
            list.Add((c, s, null));
        }
        list.Sort((a, b) =>
        {
            var byScore = b.Item2.CompareTo(a.Item2);
            if (Math.Abs(b.Item2 - a.Item2) > 1e-9) return byScore;
            var byLast = b.Item1.LastSuccessful.CompareTo(a.Item1.LastSuccessful);
            return byLast != 0 ? byLast : a.Item1.Order.CompareTo(b.Item1.Order);
        });
        return list;
    }

    /// <summary>
    /// Meeting-line rule (design: Teams/Zoom keep the meeting PC's normal line). A path through an existing wired or
    /// Wi-Fi interface never changes the uplink. A Wi-Fi Direct path does when every interface that carries the
    /// default route is Wi-Fi and the adapter cannot keep its access point while running the group; an unknown
    /// capability counts as exclusive. Without any default-route interface there is no meeting line to keep.
    /// </summary>
    public static bool BreaksMeetingUplink(LocalLinkType via, IReadOnlyList<LocalInterface> interfaces, DirectCapability capability)
    {
        ArgumentNullException.ThrowIfNull(interfaces);
        if (via != LocalLinkType.WiFiDirect) return false;
        var uplinks = interfaces.Where(i => i.IsUp && i.CarriesDefaultRoute && i.Type != LocalLinkType.WiFiDirect).ToList();
        if (uplinks.Count == 0) return false;
        if (capability == DirectCapability.Concurrent) return false;
        return uplinks.All(u => u.Type == LocalLinkType.WiFi);
    }

    public static string LinkNameJa(LocalLinkType t) => t switch
    {
        LocalLinkType.Loopback => "ループバック",
        LocalLinkType.Ethernet => "有線",
        LocalLinkType.WiFi => "Wi-Fi",
        LocalLinkType.WiFiDirect => "Wi-Fi Direct",
        LocalLinkType.Virtual => "仮想アダプター",
        _ => "その他",
    };

    public static string SourceNameJa(EndpointSource s) => s switch
    {
        EndpointSource.Known => "前回接続先",
        EndpointSource.Learned => "相手の通知",
        EndpointSource.Discovery => "自動探索",
        EndpointSource.Manual => "手動指定",
        _ => "仲介",
    };

    /// <summary>Short Japanese reason why <paramref name="c"/> is tried first.</summary>
    public static string DescribeJa(ConnectCandidate c)
    {
        ArgumentNullException.ThrowIfNull(c);
        var parts = new List<string> { LinkNameJa(c.LocalLink) + "経由", c.SameSubnet ? "同一サブネット" : "別サブネット", SourceNameJa(c.Source) };
        if (c.History is { } h && !double.IsNaN(h.RttMs))
            parts.Add(FormattableString.Invariant($"前回 往復{h.RttMs:0.#}ms 損失{(double.IsNaN(h.LossRate) ? 0 : h.LossRate):P0}"));
        if (c.LastSuccessful) parts.Add("前回成功");
        if (c.ConsecutiveFailures > 0) parts.Add($"失敗{c.ConsecutiveFailures}回");
        if (!c.Routable) parts.Add("経路なし");
        return string.Join("・", parts);
    }

    public static string ReasonJa(string reason) => reason switch
    {
        "initial" => "初回選択",
        "current-failed" => "現経路の障害で切替",
        "keep" => "現経路を維持",
        "challenger-pending" => "より良い候補を観察中",
        "switch-interval" => "直前に切替済みのため維持",
        "switched-better" => "より良い経路へ切替",
        "no-usable-path" => "使用できる経路なし",
        _ => reason,
    };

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
            _lastChange = _time.GetTimestamp();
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
        if (_time.GetElapsedTime(_lastChange, now) < MinSwitchInterval) return new(_current, "switch-interval", ranking);
        _current = best.Item1;
        _challenger = null;
        _lastChange = now;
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
