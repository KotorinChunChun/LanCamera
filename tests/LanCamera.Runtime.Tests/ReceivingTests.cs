using System.Text.Json.Nodes;
using LanCamera.Core;
using LanCamera.Runtime.Net;

namespace LanCamera.Runtime.Tests;

/// <summary>v0.1.7: a registration alone receives nothing, 映像を受信 per PC, and disabled cameras. Loopback test profile only.</summary>
public sealed class ReceivingTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "lcm-receiving-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private async Task<LanCameraNode> StartAsync(string name, NodeRole role = NodeRole.Both, bool confirm = false)
    {
        var profile = new NodeProfile
        {
            Name = name, TestProfile = true, ControlPort = 0, MediaPort = 0, OutputChannel = null, RegisterVirtualCamera = false, PhysicalCamerasEnabled = false,
            DiscoveryEnabled = false, Role = role, ConfirmBeforeProgram = confirm, TestSources = [new TestSourceSettings(1, 640, 360, 30, "T1"), new TestSourceSettings(2, 640, 360, 30, "T2")],
        };
        var node = new LanCameraNode(Path.Combine(_dir, name), NodeProfile.LoadOrCreate(Path.Combine(_dir, name, "profile.json"), () => profile));
        await node.StartAsync();
        return node;
    }

    private static async Task Until(Func<bool> condition, string what)
    {
        for (var i = 0; i < 800 && !condition(); i++) await Task.Delay(25);
        Assert.True(condition(), what);
    }

    private static async Task PairAsync(LanCameraNode from, LanCameraNode to)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await from.PairWithAsync("127.0.0.1", to.ControlEndPoint!.Port, to.OpenPairing(TimeSpan.FromMinutes(1)).Pin, cts.Token);
    }

    private static int Users(LanCameraNode n, string key) => n.Sources.Find(key)!.Users;
    private static InputRef[] Program(LanCameraNode n) => [.. n.Switcher!.Snapshot().Program.Inputs];
    private static CommandResult Use(LanCameraNode n, InputRef i) => n.Switcher!.Execute(new UseInputCommand(Guid.NewGuid().ToString("N"), CommandSource.Desktop, i, true));
    private static bool Pictured(LanCameraNode n, InputRef i) { using var f = n.AcquireView(i, 0, out _); return f is not null; }

    [Fact]
    public async Task A_new_registration_receives_nothing_until_it_is_switched_on_for_each_direction()
    {
        await using var a = await StartAsync("a", NodeRole.Sender);
        await using var b = await StartAsync("b");
        await PairAsync(b, a);
        var (t1, t2) = (new InputRef(a.Identity.DeviceId, "test-1"), new InputRef(a.Identity.DeviceId, "test-2"));
        string State() => b.Inputs().Single(i => i.Input == t1).State;
        using var view = b.BeginViewing();
        await Until(() => b.Inputs().Any(i => i.Input == t1), "names are told");
        await Task.Delay(700);
        Assert.Equal("受信オフ", State());
        Assert.True(b.Peers()[0] is { Connected: true, Receiving: false });
        Assert.Equal((0, 0, 0), (a.Subscriptions.Count, Users(a, "test-1"), Program(b).Length)); // not even for the tiles, and not used by itself

        b.SetReceiving(a.Identity.DeviceId, true);
        await Until(() => Program(b).ToHashSet().SetEquals([t1, t2]), "now used by itself");
        await Until(() => Pictured(b, t1) && State() == "受信中", "received");
        Assert.False(a.IsReceiving(b.Identity.DeviceId)); // the other direction is the other PC's choice

        b.SetReceiving(a.Identity.DeviceId, false);
        await Until(() => a.Subscriptions.Count == 0 && Users(a, "test-1") == 0 && Users(a, "test-2") == 0, "asked for nothing: the sender's cameras stop");
        Assert.Empty(b.Switcher!.Snapshot().Preview.Inputs);
        await Until(() => Program(b).Length == 0, "left 本番");
        Assert.Equal("受信オフ", State());
        Assert.True(b.Peers()[0].Connected);
        Use(b, t1); // also a recalled scene may refer to it
        await Task.Delay(500);
        Assert.Equal(0, a.Subscriptions.Count);

        b.SetReceiving(a.Identity.DeviceId, true);
        await Until(() => Pictured(b, t1) && Pictured(b, t2), "back");
        Assert.True(b.RevokePeer(a.Identity.DeviceId));
        a.RevokePeer(b.Identity.DeviceId);
        await PairAsync(b, a);
        Assert.False(b.IsReceiving(a.Identity.DeviceId)); // a new registration starts from off again
    }

    [Fact]
    public async Task Pcs_registered_before_the_update_stay_received()
    {
        string first;
        await using (var a = await StartAsync("a", NodeRole.Sender))
        await using (var b = await StartAsync("b"))
        {
            await PairAsync(b, a);
            first = a.Identity.DeviceId;
        }
        var path = Path.Combine(_dir, "b", "profile.json");
        var old = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        Assert.True(old.Remove("ReceivePeers") && old.Remove("DisabledCameraKeys")); // as written by v0.1.6
        File.WriteAllText(path, old.ToJsonString());
        await using (var c = await StartAsync("c", NodeRole.Sender))
        {
            await using (var b = await StartAsync("b"))
            {
                Assert.True(b.IsReceiving(first));
                Assert.All(b.Sources.Sources, s => Assert.True(s.Enabled));
                await PairAsync(c, b); // here the other side connects: nothing else is saved on b
                await Until(() => b.Peers().Any(p => p.DeviceId == c.Identity.DeviceId), "registered");
            }
            await using (var b = await StartAsync("b"))
            {
                Assert.True(b.IsReceiving(first));
                Assert.False(b.IsReceiving(c.Identity.DeviceId));
            }
        }
    }

    [Fact]
    public async Task A_disabled_camera_is_not_opened_listed_or_sent_and_keeps_its_sending_choice()
    {
        await using var b = await StartAsync("b");
        InputRef own;
        await using (var a = await StartAsync("a"))
        {
            own = a.LocalInput("test-1");
            await PairAsync(b, a);
            b.SetReceiving(a.Identity.DeviceId, true);
            using var view = a.BeginViewing();
            Use(a, own);
            await Until(() => Program(a).SequenceEqual([own]) && a.Subscriptions.Count == 2 && Users(a, "test-1") > 0, "used and sent");
            a.SetCameraEnabled("test-1", false);
            await Until(() => Users(a, "test-1") == 0, "released");
            Assert.Empty(a.Switcher!.Snapshot().Preview.Inputs);
            await Until(() => Program(a).Length == 0, "left 本番");
            Assert.DoesNotContain(a.Inputs(), i => i.Input == own);
            Assert.Equal("test-2", Assert.Single(a.AdvertisedInputs()).Key);
            await Until(() => b.Peers()[0] is { Inputs.Count: 1, CamerasOff: 0 }, "the other side no longer knows of it");
            Assert.ThrowsAny<Exception>(() => a.Sources.Find("test-1")!.Acquire());
            Use(a, own); // a recalled scene must not open it either
            await Task.Delay(500);
            Assert.Equal(0, Users(a, "test-1"));
            a.SetCameraEnabled("test-1", false);
        }
        await using (var a = await StartAsync("a"))
        {
            using var view = a.BeginViewing();
            await Until(() => Users(a, "test-2") > 0, "the other one runs");
            Assert.False(a.Sources.Find("test-1")!.Enabled);
            Assert.Equal(0, Users(a, "test-1"));
            a.SetCameraEnabled("test-1", true);
            await Until(() => Pictured(a, own), "seen again");
            Assert.Equal(2, a.AdvertisedInputs().Count); // 配信 as before
            Assert.Empty(a.Switcher!.Snapshot().Preview.Inputs); // 使用 is the user's choice
        }
    }

    [Fact]
    public async Task Disabling_leaves_the_program_also_where_a_take_is_confirmed()
    {
        await using var a = await StartAsync("a", confirm: true);
        var (one, two) = (a.LocalInput("test-1"), a.LocalInput("test-2"));
        Use(a, one);
        Use(a, two);
        await Until(() => a.Switcher!.Execute(new TakeCommand(Guid.NewGuid().ToString("N"), CommandSource.Desktop, Transition.Cut)).Ok, "taken");
        a.SetCameraEnabled("test-1", false);
        Assert.Equal([two], Program(a));
        Assert.Equal([two], a.Switcher!.Snapshot().Preview.Inputs);
    }
}
