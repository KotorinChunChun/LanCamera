using System.Net;
using LanCamera.Core;
using LanCamera.Runtime.Net;

namespace LanCamera.Runtime.Tests;

/// <summary>v0.1.2: 配信を停止 is kept, the reason of a missing picture, and the list of PCs to add. Loopback test profile only.</summary>
public sealed class SendingStateTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "lcm-sending-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private async Task<LanCameraNode> StartAsync(string name, NodeRole role, params TestSourceSettings[] sources)
    {
        var profile = new NodeProfile
        {
            TestProfile = true, ControlPort = 0, MediaPort = 0, OutputChannel = null, RegisterVirtualCamera = false, PhysicalCamerasEnabled = false,
            DiscoveryEnabled = false, Role = role, TestSourcesAllowed = false, TestSources = [.. sources],
        };
        var path = Path.Combine(_dir, name, "profile.json");
        var node = new LanCameraNode(Path.Combine(_dir, name), NodeProfile.LoadOrCreate(path, () => profile));
        await node.StartAsync();
        return node;
    }

    [Fact]
    public async Task Profile_write_failure_does_not_grant_permission_or_prevent_an_immediate_stop()
    {
        await using var node = await StartAsync("write", NodeRole.Sender);
        using (File.Open(node.ProfilePath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var failure = Record.Exception(() => node.UpdateProfile(p => p with { ProgramPeers = ["peer"] }));
            Assert.True(failure is IOException or UnauthorizedAccessException);
            Assert.False(node.IsProgramPeer("peer"));
            node.StopAllSending();
            Assert.True(node.SendingStopped);
            Assert.True(node.SendingStateSaveFailed);
        }
        node.StopAllSending();
        Assert.False(node.SendingStateSaveFailed);
        Assert.True(NodeProfile.LoadOrCreate(node.ProfilePath, () => new NodeProfile()).SendingStopped);
    }

    private static async Task Until(Func<bool> condition, string what)
    {
        for (var i = 0; i < 600 && !condition(); i++) await Task.Delay(25);
        Assert.True(condition(), what);
    }

    [Fact]
    public async Task The_receiver_can_tell_why_a_used_camera_has_no_picture_and_a_stop_survives_a_restart()
    {
        var source = new TestSourceSettings(1, 640, 360, 30, "T1");
        await using var b = await StartAsync("b", NodeRole.Both);
        InputRef t1;
        string State() => b.Inputs().Single(i => i.Input == t1).State;
        await using (var a = await StartAsync("a", NodeRole.Sender, source))
        {
            t1 = new InputRef(a.Identity.DeviceId, "test-1");
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await b.PairWithAsync("127.0.0.1", a.ControlEndPoint!.Port, a.OpenPairing(TimeSpan.FromMinutes(1)).Pin, cts.Token);
            b.SetReceiving(a.Identity.DeviceId, true);
            await Until(() => b.Peers().Any(p => p.Connected && p.CamerasOff == 1), "one camera, not offered");
            Assert.Empty(b.Peers()[0].Inputs); // only the count is told, never the name
            a.SetCameraAllowed("test-1", true);
            await Until(() => b.Peers()[0].CamerasOff == 0 && b.Inputs().Any(i => i.Input == t1), "offered");
            await Until(() => State() == "受信中", "received");
            a.StopAllSending();
            await Until(() => State() == "相手の配信がオフです", "stopped");
            Assert.True(a.Profile.SendingStopped);
        }
        await Until(() => State() == "接続していません", "gone");
        await using (var a = await StartAsync("a", NodeRole.Sender, source))
        {
            Assert.True(a.SendingStopped);
            Assert.Empty(a.AdvertisedInputs());
            a.ResumeSending();
            Assert.Single(a.AdvertisedInputs());
        }
        await using (var a = await StartAsync("a", NodeRole.Sender, source)) Assert.False(a.SendingStopped);
    }

    [Theory]
    [InlineData(false, 3, "接続していません")]
    [InlineData(true, 1, "相手の配信がオフです")]
    [InlineData(true, 0, "相手のカメラが外れています")]
    [InlineData(true, null, "相手から届いていません")]
    public void Reasons_of_an_absent_camera(bool connected, int? off, string text) => Assert.Equal(text, InputText.Away(connected, off));

    [Theory]
    [InlineData("受信中", "受信中")]
    [InlineData("拒否: sending-stopped", "相手の配信がオフです")]
    [InlineData("拒否: <b>x</b>", "相手が受信を許可していません")]
    public void Protocol_reasons_are_not_shown(string state, string text) => Assert.Equal(text, InputText.Received(state));

    [Theory]
    [InlineData("timeout", "応答がありません")]
    [InlineData("auth: AuthenticationException", "相手を確認できません。登録し直してください")]
    [InlineData("No connection could be made", "接続できません（再試行中）")]
    public void Connection_errors_are_japanese(string error, string text) => Assert.Equal(text, InputText.Error(error));

    [Fact]
    public void Candidates_are_unregistered_and_seen_recently()
    {
        var now = DateTimeOffset.UtcNow;
        DiscoveredDevice Seen(string id, int secondsAgo) => new(id, id, new IPEndPoint(IPAddress.Loopback, 47600), false, now.AddSeconds(-secondsAgo));
        var list = LanCameraNode.PairingCandidates([Seen("new", 2), Seen("registered", 2), Seen("old", 30)], id => id == "registered", now);
        Assert.Equal("new", Assert.Single(list).DeviceId);
    }

    /// <summary>From a real signed announcement to the pairing (the packet is handed over: test profiles never search).</summary>
    [Fact]
    public async Task A_found_pc_is_listed_paired_by_pin_and_leaves_the_list()
    {
        await using var a = await StartAsync("a", NodeRole.Sender);
        await using var b = await StartAsync("b", NodeRole.Both);
        var broken = System.Text.Encoding.UTF8.GetBytes("""{"V":1,"ControlPort":1,"Time":0}""");
        b.OnAnnouncement(broken, IPAddress.Parse("127.0.0.2"));
        b.OnAnnouncement("null"u8.ToArray(), IPAddress.Parse("127.0.0.3"));
        Assert.Empty(b.PairingCandidates());
        b.OnAnnouncement(a.CreateAnnouncement(), IPAddress.Loopback);
        var found = Assert.Single(b.PairingCandidates());
        Assert.Equal(a.ControlEndPoint, found.ControlEndPoint);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var peer = await b.PairWithAsync(found.ControlEndPoint.Address.ToString(), found.ControlEndPoint.Port, a.OpenPairing(TimeSpan.FromMinutes(1)).Pin, cts.Token);
        Assert.Equal(found.DeviceId, peer.DeviceId);
        Assert.Empty(b.PairingCandidates());
    }

    /// <summary>A peer older than v0.1.2 sends no count: unknown, not zero.</summary>
    [Fact]
    public void Older_peers_are_understood()
    {
        var hello = System.Text.Json.JsonSerializer.Deserialize<HelloBody>("""{"Version":1,"Name":"x","Role":"Both","Link":"Other","MediaPort":1,"Inputs":[],"PtzSupported":false}""");
        Assert.Null(hello!.CamerasOff);
    }
}