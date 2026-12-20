using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using LanCamera.Core;
using LanCamera.Runtime.Net;
using LanCamera.Transport;

namespace LanCamera.Runtime.Tests;

/// <summary>The peer link really tries endpoints in <see cref="PathSelector"/> order (fake routes and connector; nothing
/// is sent on the network).</summary>
public class PeerLinkTests
{
    private sealed class FakeRoutes(Dictionary<string, LocalLinkType> map) : IRouteInspector
    {
        public RouteInfo Inspect(IPAddress remote) => new(map.GetValueOrDefault(remote.ToString(), LocalLinkType.Other), true, true, false);
    }

    private static readonly Dictionary<string, LocalLinkType> Kinds = new()
    {
        ["10.0.0.1"] = LocalLinkType.Virtual,
        ["10.0.0.2"] = LocalLinkType.WiFi,
        ["10.0.0.3"] = LocalLinkType.Ethernet,
        ["10.0.0.4"] = LocalLinkType.WiFi,
    };

    private static IPEndPoint Ep(string a) => new(IPAddress.Parse(a), 5000);

    private sealed class Harness : IDisposable
    {
        private readonly CancellationTokenSource _cts = new();
        public readonly BlockingCollection<IPEndPoint> Attempts = [];
        public volatile bool Connected;
        public Func<IPEndPoint, bool> Succeeds = _ => false;

        public Harness()
        {
            Link = new PeerLink("peer", () => Connected, (ep, ct) =>
            {
                if (!Succeeds(ep)) throw new SocketException((int)SocketError.ConnectionRefused);
                Connected = true;
                return Task.FromResult<ControlConnection>(null!); // the fake node below never touches it
            }, _ => { }, new FakeRoutes(Kinds), null);
            Link.Attempting += ep => Attempts.Add(ep);
        }

        public PeerLink Link { get; }

        public void Start() => Link.Start(_cts.Token);

        public List<string> Take(int n)
        {
            var list = new List<string>();
            for (var i = 0; i < n; i++)
            {
                Assert.True(Attempts.TryTake(out var ep, TimeSpan.FromSeconds(10)), "no attempt");
                list.Add(ep!.Address.ToString());
            }
            return list;
        }

        public void Dispose()
        {
            _cts.Cancel();
            Link.Dispose();
            _cts.Dispose();
        }
    }

    [Fact]
    public void Attempts_follow_the_ranking_not_the_insertion_order()
    {
        using var h = new Harness();
        // Added wired first, virtual last: the old link tried newest first (virtual, Wi-Fi, wired).
        h.Link.AddEndpoint(Ep("10.0.0.3"), EndpointSource.Known);
        h.Link.AddEndpoint(Ep("10.0.0.2"), EndpointSource.Discovery);
        h.Link.AddEndpoint(Ep("10.0.0.1"), EndpointSource.Broker);
        h.Start();
        Assert.Equal(["10.0.0.3", "10.0.0.2", "10.0.0.1"], h.Take(3));
        Assert.Equal("10.0.0.3:5000, 10.0.0.2:5000, 10.0.0.1:5000", h.Link.EndpointsText);
        Assert.Equal(3, h.Link.CandidateCount);
    }

    [Fact]
    public void Path_failure_moves_the_next_round_to_the_alternative_and_says_why()
    {
        using var h = new Harness { Succeeds = ep => ep.Address.ToString() == "10.0.0.2" };
        h.Link.AddEndpoint(Ep("10.0.0.4"), EndpointSource.Discovery);
        h.Link.AddEndpoint(Ep("10.0.0.2"), EndpointSource.Known);
        h.Start();
        Assert.Equal(["10.0.0.2"], h.Take(1)); // equal Wi-Fi: newest first
        SpinWait.SpinUntil(() => h.Link.Reason is not null, TimeSpan.FromSeconds(5));
        Assert.StartsWith("選択: Wi-Fi経由", h.Link.Reason, StringComparison.Ordinal);
        h.Link.ReportRtt(TimeSpan.FromMilliseconds(4));

        // The Wi-Fi path dies (heartbeat timeout): the previous endpoint is penalised, the alternative goes first.
        h.Succeeds = ep => ep.Address.ToString() == "10.0.0.4";
        h.Connected = false;
        h.Link.SessionEnded("heartbeat-timeout");
        Assert.Equal(["10.0.0.4"], h.Take(1));
        SpinWait.SpinUntil(() => h.Link.Reason?.StartsWith("切替", StringComparison.Ordinal) == true, TimeSpan.FromSeconds(5));
        Assert.StartsWith("切替（前の経路が切断）", h.Link.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Media_only_failure_uses_another_address_once_then_holds()
    {
        using var h = new Harness { Succeeds = _ => true, Connected = true };
        var a = Ep("10.0.0.3");
        var b = Ep("10.0.0.4");
        h.Link.AddEndpoint(a, EndpointSource.Known);
        h.Link.SessionStarted(a, true, LocalLinkType.Ethernet);
        Assert.False(h.Link.TryMediaFailover());
        h.Link.AddEndpoint(b, EndpointSource.Discovery);
        Assert.True(h.Link.TryMediaFailover());
        Assert.False(h.Link.TryMediaFailover());
        h.Link.SessionEnded("local-closed");
        h.Connected = false;
        h.Start();
        Assert.Equal(["10.0.0.4"], h.Take(1));
        h.Link.SessionStarted(b, true, LocalLinkType.WiFi);
        Assert.False(h.Link.TryMediaFailover());
    }

    [Fact]
    public void Orderly_close_keeps_the_proven_endpoint_first()
    {
        using var h = new Harness { Succeeds = ep => ep.Address.ToString() == "10.0.0.2" };
        h.Link.AddEndpoint(Ep("10.0.0.2"), EndpointSource.Known);
        h.Link.AddEndpoint(Ep("10.0.0.4"), EndpointSource.Discovery);
        h.Start();
        Assert.Equal(["10.0.0.4", "10.0.0.2"], h.Take(2)); // newest first among equals; .4 refuses
        SpinWait.SpinUntil(() => h.Link.Reason is not null, TimeSpan.FromSeconds(5));
        Assert.Contains("上位1件は接続失敗", h.Link.Reason, StringComparison.Ordinal);
        h.Connected = false;
        h.Link.SessionEnded("remote-closed: restart"); // the peer restarted, the path is fine
        Assert.Equal(["10.0.0.2"], h.Take(1));
    }
}
