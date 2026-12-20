using System.Net;

namespace LanCamera.Core.Tests;

/// <summary>Ranking before connecting, the meeting-line rule and anti-flap of <see cref="PathSelector"/> (simulated
/// interfaces and measurements; no OS calls).</summary>
public class PathRankingTests
{
    private static int _port = 40000;

    private static ConnectCandidate C(LocalLinkType link, bool sameSubnet = true, int order = 0, bool last = false, int failures = 0,
        PathMetrics? history = null, bool routable = true, bool breaks = false, EndpointSource source = EndpointSource.Discovery)
        => new(new IPEndPoint(IPAddress.Parse("10.0.0.2"), Interlocked.Increment(ref _port)), link, sameSubnet, source, order)
        {
            LastSuccessful = last,
            ConsecutiveFailures = failures,
            History = history,
            Routable = routable,
            BreaksMeetingUplink = breaks,
        };

    private static PathMetrics M(double rtt, double loss) => new(rtt, double.NaN, loss, double.NaN, null, DateTimeOffset.UtcNow);

    private static List<LocalLinkType> Order(params ConnectCandidate[] cs)
        => [.. PathSelector.RankForConnect(cs).Where(r => r.Excluded is null).Select(r => r.Candidate.LocalLink)];

    [Fact]
    public void Wired_before_wifi_before_virtual_regardless_of_insertion_order()
    {
        // Insertion order (Order 0 first) is the opposite of the expected ranking.
        var r = Order(C(LocalLinkType.Virtual, order: 0), C(LocalLinkType.WiFi, order: 1), C(LocalLinkType.Ethernet, order: 2));
        Assert.Equal([LocalLinkType.Ethernet, LocalLinkType.WiFi, LocalLinkType.Virtual], r);
    }

    [Fact]
    public void Last_successful_wifi_does_not_hide_a_wired_endpoint_but_breaks_ties()
    {
        Assert.Equal(LocalLinkType.Ethernet, Order(C(LocalLinkType.WiFi, last: true, order: 0), C(LocalLinkType.Ethernet, order: 1))[0]);
        var a = C(LocalLinkType.WiFi, order: 0);
        var b = C(LocalLinkType.WiFi, order: 1, last: true);
        Assert.Same(b, PathSelector.RankForConnect([a, b])[0].Candidate);
        // Fully equal: insertion order decides.
        var x = C(LocalLinkType.WiFi, order: 1);
        var y = C(LocalLinkType.WiFi, order: 0);
        Assert.Same(y, PathSelector.RankForConnect([x, y])[0].Candidate);
    }

    [Fact]
    public void Same_subnet_is_preferred_over_a_routed_endpoint_of_the_same_kind()
    {
        var routed = C(LocalLinkType.WiFi, sameSubnet: false, order: 0);
        var local = C(LocalLinkType.WiFi, sameSubnet: true, order: 1);
        Assert.Same(local, PathSelector.RankForConnect([routed, local])[0].Candidate);
    }

    [Fact]
    public void Measured_history_moves_a_lossy_previous_path_behind_an_alternative()
    {
        var lossy = C(LocalLinkType.WiFi, last: true, order: 0, history: M(40, 0.2));
        var fresh = C(LocalLinkType.WiFi, order: 1);
        Assert.Same(fresh, PathSelector.RankForConnect([lossy, fresh])[0].Candidate);
        var good = C(LocalLinkType.WiFi, last: true, order: 1, history: M(3, 0));
        Assert.Same(good, PathSelector.RankForConnect([C(LocalLinkType.WiFi, order: 0), good])[0].Candidate);
    }

    [Fact]
    public void Failures_and_missing_routes_push_an_endpoint_down()
    {
        var failing = C(LocalLinkType.Ethernet, failures: 2, order: 0);
        var wifi = C(LocalLinkType.WiFi, order: 1);
        Assert.Same(wifi, PathSelector.RankForConnect([failing, wifi])[0].Candidate);
        var noRoute = C(LocalLinkType.Loopback, routable: false, order: 0);
        var virt = C(LocalLinkType.Virtual, order: 1);
        var ranked = PathSelector.RankForConnect([noRoute, virt]);
        Assert.Same(virt, ranked[0].Candidate);
        Assert.Same(noRoute, ranked[1].Candidate); // still tried, last
    }

    [Fact]
    public void Direct_is_ranked_above_infrastructure_wifi_when_it_keeps_the_meeting_line()
    {
        Assert.Equal([LocalLinkType.Ethernet, LocalLinkType.WiFiDirect, LocalLinkType.WiFi],
            Order(C(LocalLinkType.WiFi, order: 0), C(LocalLinkType.WiFiDirect, order: 1), C(LocalLinkType.Ethernet, order: 2)));
        var ranked = PathSelector.RankForConnect([C(LocalLinkType.WiFiDirect, breaks: true, order: 0), C(LocalLinkType.WiFi, order: 1)]);
        Assert.Equal(LocalLinkType.WiFi, ranked[0].Candidate.LocalLink);
        Assert.Equal("breaks-meeting-uplink", ranked[1].Excluded);
    }

    private static LocalInterface If(LocalLinkType t, bool defaultRoute, bool up = true)
        => new(t.ToString(), t.ToString(), t, [IPAddress.Parse("192.168.1.10")], up, defaultRoute) { PrefixLengths = [24] };

    [Fact]
    public void Meeting_line_rule_excludes_direct_only_when_it_would_take_the_company_wifi_away()
    {
        var wifiOnly = new[] { If(LocalLinkType.WiFi, true), If(LocalLinkType.WiFiDirect, false) };
        Assert.True(PathSelector.BreaksMeetingUplink(LocalLinkType.WiFiDirect, wifiOnly, DirectCapability.Unknown));
        Assert.True(PathSelector.BreaksMeetingUplink(LocalLinkType.WiFiDirect, wifiOnly, DirectCapability.Exclusive));
        Assert.False(PathSelector.BreaksMeetingUplink(LocalLinkType.WiFiDirect, wifiOnly, DirectCapability.Concurrent));
        // Wired company line stays: direct on the Wi-Fi radio does not matter for the meeting.
        var wired = new[] { If(LocalLinkType.Ethernet, true), If(LocalLinkType.WiFi, true) };
        Assert.False(PathSelector.BreaksMeetingUplink(LocalLinkType.WiFiDirect, wired, DirectCapability.Exclusive));
        // Existing interfaces never change the uplink; no uplink means nothing to keep.
        Assert.False(PathSelector.BreaksMeetingUplink(LocalLinkType.WiFi, wifiOnly, DirectCapability.Exclusive));
        Assert.False(PathSelector.BreaksMeetingUplink(LocalLinkType.WiFiDirect, [If(LocalLinkType.WiFi, true, up: false)], DirectCapability.Exclusive));
    }

    [Fact]
    public void Subnet_test_uses_the_prefix_length()
    {
        var i = If(LocalLinkType.WiFi, true);
        Assert.True(i.OnSubnet(IPAddress.Parse("192.168.1.200")));
        Assert.False(i.OnSubnet(IPAddress.Parse("192.168.2.1")));
        Assert.True(LocalInterface.SameSubnet(IPAddress.Parse("10.1.2.3"), 20, IPAddress.Parse("10.1.15.1")));
        Assert.False(LocalInterface.SameSubnet(IPAddress.Parse("10.1.2.3"), 20, IPAddress.Parse("10.1.16.1")));
        Assert.False(LocalInterface.SameSubnet(IPAddress.Parse("10.1.2.3"), 24, IPAddress.IPv6Loopback));
    }

    [Fact]
    public void Japanese_reason_names_the_link_and_history()
    {
        var text = PathSelector.DescribeJa(C(LocalLinkType.Ethernet, last: true, history: M(2.5, 0.01), source: EndpointSource.Known));
        Assert.Contains("有線経由", text, StringComparison.Ordinal);
        Assert.Contains("前回接続先", text, StringComparison.Ordinal);
        Assert.Contains("往復2.5ms", text, StringComparison.Ordinal);
        Assert.Contains("前回成功", text, StringComparison.Ordinal);
    }
}

public class PathSwitchingTests
{
    private static readonly IPEndPoint Ep = new(IPAddress.Loopback, 1);
    private static PathCandidate P(string id, PathKind k, bool breaks = false) => new(id, k, Ep, "if") { Authenticated = true, BreaksMeetingUplink = breaks };
    private static PathMetrics M(double rtt, double loss) => new(rtt, 2, loss, 20000, null, DateTimeOffset.UtcNow);

    private static readonly (double Rtt, double Loss) Good = (2, 0), Bad = (60, 0.08);

    private static PathDecision Step(PathSelector s, ManualTime t, (double Rtt, double Loss) a, (double Rtt, double Loss) b, double seconds = 1)
    {
        t.Advance(TimeSpan.FromSeconds(seconds));
        return s.Evaluate([(P("a", PathKind.WiFiInfrastructure), M(a.Rtt, a.Loss)), (P("b", PathKind.WiFiDirect), M(b.Rtt, b.Loss))]);
    }

    [Fact]
    public void Direct_kind_is_selected_on_merit()
    {
        var t = new ManualTime();
        var s = new PathSelector(t);
        var d = Step(s, t, Bad, Good);
        Assert.Equal("b", d.Selected!.Id);
        Assert.Equal("initial", d.Reason);
    }

    [Fact]
    public void Short_swings_never_switch_because_the_dwell_restarts()
    {
        var t = new ManualTime();
        var s = new PathSelector(t);
        Assert.Equal("a", Step(s, t, Good, Bad).Selected!.Id);
        t.Advance(s.MinSwitchInterval); // interval is not the limiting factor here
        for (var i = 0; i < 30; i++)
        {
            // b is clearly better for 3 s, then a for 1 s: never sustained for the 5 s dwell.
            var d = i % 4 == 3 ? Step(s, t, Good, Bad) : Step(s, t, Bad, Good);
            Assert.Equal("a", d.Selected!.Id);
        }
    }

    [Fact]
    public void Sustained_improvement_switches_after_dwell_then_anti_flap_holds_for_the_minimum_interval()
    {
        var t = new ManualTime();
        var s = new PathSelector(t) { Dwell = TimeSpan.FromSeconds(5), MinSwitchInterval = TimeSpan.FromSeconds(20) };
        Assert.Equal("a", Step(s, t, Good, Bad).Selected!.Id);
        t.Advance(TimeSpan.FromSeconds(30));
        PathDecision d = Step(s, t, Bad, Good);
        Assert.Equal("challenger-pending", d.Reason);
        for (var i = 0; i < 4; i++) Assert.Equal("a", Step(s, t, Bad, Good).Selected!.Id);
        d = Step(s, t, Bad, Good);
        Assert.Equal("b", d.Selected!.Id);
        Assert.Equal("switched-better", d.Reason);
        var switchedAt = 0;
        // Now a becomes clearly better at once: dwell passes after 5 s but the 20 s interval keeps b.
        for (var i = 1; i <= 25; i++)
        {
            d = Step(s, t, Good, Bad);
            if (d.Selected!.Id == "a") { switchedAt = i; break; }
            Assert.True(d.Reason is "challenger-pending" or "switch-interval", d.Reason);
        }
        Assert.Equal(20, switchedAt);
        Assert.Equal("switched-better", d.Reason);
    }

    [Fact]
    public void A_failed_path_is_replaced_at_once_even_inside_the_interval()
    {
        var t = new ManualTime();
        var s = new PathSelector(t);
        Assert.Equal("a", Step(s, t, Good, Bad).Selected!.Id);
        var d = Step(s, t, (2, 0.5), Bad);
        Assert.Equal("b", d.Selected!.Id);
        Assert.Equal("current-failed", d.Reason);
        Assert.Equal("現経路の障害で切替", PathSelector.ReasonJa(d.Reason));
    }

    [Fact]
    public void A_better_path_that_breaks_the_meeting_line_is_never_taken()
    {
        var t = new ManualTime();
        var s = new PathSelector(t);
        for (var i = 0; i < 60; i++)
        {
            t.Advance(TimeSpan.FromSeconds(1));
            var d = s.Evaluate([(P("wifi", PathKind.WiFiInfrastructure), M(30, 0.05)), (P("direct", PathKind.WiFiDirect, breaks: true), M(1, 0))]);
            Assert.Equal("wifi", d.Selected!.Id);
        }
    }
}
