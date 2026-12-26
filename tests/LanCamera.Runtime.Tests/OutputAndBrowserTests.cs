using LanCamera.Core;
using LanCamera.Runtime.Native;
using LanCamera.Runtime.Net;

namespace LanCamera.Runtime.Tests;

/// <summary>v0.1.0: automatic use, restored output, capture while viewed, browser cameras. Loopback test profile only.</summary>
public sealed class OutputAndBrowserTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "lcm-output-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private async Task<LanCameraNode> StartAsync(Func<NodeProfile, NodeProfile>? change = null, string name = "n")
    {
        var profile = new NodeProfile
        {
            TestProfile = true, ControlPort = 0, MediaPort = 0, OutputChannel = null, RegisterVirtualCamera = false, PhysicalCamerasEnabled = false,
            DiscoveryEnabled = false, TestSources = [new TestSourceSettings(1, 640, 360, 30, "T1"), new TestSourceSettings(2, 640, 360, 30, "T2")],
        };
        var node = new LanCameraNode(Path.Combine(_dir, name), change?.Invoke(profile) ?? profile);
        await node.StartAsync();
        return node;
    }

    private static async Task Until(Func<bool> condition, string what, int seconds = 15)
    {
        for (var i = 0; i < seconds * 40 && !condition(); i++) await Task.Delay(25);
        Assert.True(condition(), what);
    }

    private static CommandResult Use(LanCameraNode n, InputRef i, bool on = true) => n.Switcher!.Execute(new UseInputCommand(Guid.NewGuid().ToString("N"), CommandSource.Desktop, i, on));
    private static InputRef[] Program(LanCameraNode n) => [.. n.Switcher!.Snapshot().Program.Inputs];
    private static int Users(LanCameraNode n, string key) => n.Sources.Find(key)!.Users;

    [Fact]
    public async Task Stop_blocks_browser_program_tiles_and_zoom_until_resume()
    {
        await using var node = await StartAsync();
        var input = new InputRef(node.Identity.DeviceId, "test-1");
        Use(node, input);
        using var bridge = new RemoteBridge(node);
        var video = bridge.Video!;
        using var program = video.WatchProgram();
        using var tiles = video.WatchInputs(null);
        bool Pictures() => video.Program(0) is not null && video.Input(input.ToString(), false, 0) is not null
            && video.Input(input.ToString(), true, 0) is not null;
        await Until(() => Program(node).Contains(input) && Pictures(), "browser receives all picture types");
        Assert.True(node.SendingBrowserVideo);
        node.StopAllSending();
        Assert.False(node.SendingBrowserVideo);
        Assert.Null(video.Program(0));
        Assert.Null(video.Input(input.ToString(), false, 0));
        Assert.Null(video.Input(input.ToString(), true, 0));
        Assert.Contains(input, Program(node)); // the local scene must stay intact
        node.ResumeSending();
        await Until(Pictures, "browser recovers without registering again");
        tiles.Dispose();
        Assert.True(node.SendingBrowserVideo);
        program.Dispose();
        Assert.False(node.SendingBrowserVideo);
    }

    private static byte[] Picture(byte shade = 120)
    {
        var bgra = new byte[320 * 180 * 4];
        Array.Fill(bgra, shade);
        return Jpeg.FromBgra(bgra, 320 * 4, 320, 180, 80);
    }

    [Fact]
    public async Task Own_cameras_start_unused_and_the_output_is_restored()
    {
        InputRef a, b;
        await using (var n = await StartAsync())
        {
            (a, b) = (n.LocalInput("test-1"), n.LocalInput("test-2"));
            await Task.Delay(300);
            Assert.Empty(Program(n));
            Assert.Equal(0, Users(n, "test-1"));
            Use(n, b);
            Use(n, a);
            n.Switcher!.Execute(new AdjustInputCommand("c", CommandSource.Desktop, a, new RectF(0, 0, 0.5f, 0.5f), null));
            await Until(() => Program(n).SequenceEqual([b, a]), "program follows");
        }
        await using (var n = await StartAsync())
        {
            await Until(() => Program(n).SequenceEqual([b, a]), "restored to program");
            Assert.Equal(0.5f, n.Switcher!.LookOf(a).Source.W);
        }
        await using (var n = await StartAsync(p => p with { ConfirmBeforeProgram = true }))
        {
            await Task.Delay(500);
            Assert.Equal([b, a], n.Switcher!.Snapshot().Preview.Inputs);
            Assert.Empty(Program(n)); // the user confirms first
        }
        File.WriteAllText(Path.Combine(_dir, "n", "output.json"), "{ broken");
        await using (var n = await StartAsync()) Assert.Empty(n.Switcher!.Snapshot().Preview.Inputs);
    }

    [Fact]
    public async Task Cameras_are_captured_while_viewed_or_used_and_released_otherwise()
    {
        await using var n = await StartAsync();
        using (n.BeginViewing())
        {
            using var second = n.BeginViewing();
            await Until(() => Users(n, "test-1") == 1 && Users(n, "test-2") == 1, "captured for the window");
            await Until(() => { using var f = n.AcquireView(n.LocalInput("test-1"), 0, out _); return f is not null; }, "tile picture");
            Use(n, n.LocalInput("test-2"));
        }
        await Until(() => Users(n, "test-1") == 0, "unused camera released");
        Assert.Equal(1, Users(n, "test-2"));
        Use(n, n.LocalInput("test-2"), on: false);
        await Until(() => Users(n, "test-2") == 0, "released after leaving the program");
    }

    [Fact]
    public async Task Viewing_one_camera_captures_only_that_one()
    {
        await using var n = await StartAsync();
        var one = n.LocalInput("test-1");
        using (n.BeginViewing(one))
        {
            await Until(() => { using var f = n.AcquireView(one, 0, out _); return f is not null; }, "its picture");
            Assert.Equal((1, 0), (Users(n, "test-1"), Users(n, "test-2")));
            using (n.BeginViewing(one)) { }
            using (n.BeginViewing(new InputRef("nobody", "x"))) await Task.Delay(200);
            Assert.Equal((1, 0), (Users(n, "test-1"), Users(n, "test-2")));
            using (n.BeginViewing()) await Until(() => Users(n, "test-2") == 1, "all");
            await Until(() => Users(n, "test-2") == 0, "one again");
            Assert.Equal(1, Users(n, "test-1"));
        }
        await Until(() => Users(n, "test-1") == 0, "released");
    }

    [Fact]
    public async Task A_sender_only_pc_captures_for_its_tiles_too()
    {
        await using var n = await StartAsync(p => p with { Role = NodeRole.Sender });
        Assert.Null(n.Switcher);
        using (n.BeginViewing()) await Until(() => { using var f = n.AcquireView(n.LocalInput("test-1"), 0, out _); return f is not null; }, "tile picture");
        await Until(() => Users(n, "test-1") == 0, "released");
    }

    [Fact]
    public async Task Received_cameras_are_used_once_stay_out_when_unticked_and_leave_with_the_pairing()
    {
        await using var a = await StartAsync(p => p with { Role = NodeRole.Sender, TestSourcesAllowed = false }, "a");
        await using var b = await StartAsync(p => p with { TestSources = [] }, "b");
        var pin = a.OpenPairing(TimeSpan.FromMinutes(1)).Pin;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await b.PairWithAsync("127.0.0.1", a.ControlEndPoint!.Port, pin, cts.Token);
        b.SetReceiving(a.Identity.DeviceId, true);
        await Until(() => b.Peers().Any(p => p.Connected), "connected");
        await Task.Delay(300);
        Assert.Empty(b.Inputs()); // 配信 is off by default: not even offered
        a.SetCameraAllowed("test-1", true);
        var t1 = new InputRef(a.Identity.DeviceId, "test-1");
        await Until(() => Program(b).SequenceEqual([t1]), "used and on program");
        Use(b, t1, on: false);
        await Until(() => Program(b).Length == 0, "taken out");
        a.SetCameraAllowed("test-1", false);
        await Until(() => b.Inputs().Count == 0, "withdrawn");
        a.SetCameraAllowed("test-1", true);
        await Until(() => b.Inputs().Count == 1, "offered again");
        await Task.Delay(300);
        Assert.Empty(b.Switcher!.Snapshot().Preview.Inputs); // the user's choice is respected
        // Viewing receives it without putting it on the output.
        using (b.BeginViewing()) await Until(() => { using var f = b.AcquireView(t1, 0, out _); return f is not null; }, "received for the tile", 20);
        await Until(() => a.Sources.Find("test-1")!.Users == 0, "sender released after viewing");
        Use(b, t1);
        await Until(() => Program(b).SequenceEqual([t1]), "used by hand");
        Assert.True(b.RevokePeer(a.Identity.DeviceId));
        await Until(() => b.Switcher!.Snapshot().Preview.Layers.Count == 0, "removed with the pairing");
    }

    [Fact]
    public async Task Automatic_use_can_be_switched_off()
    {
        await using var n = await StartAsync(p => p with { AutoUseReceived = false });
        using var cam = n.OpenBrowserCamera("one", "スマホ", () => { })!;
        cam.PushJpeg(Picture());
        await Until(() => n.BrowserInputs()[0].Receiving, "received");
        Assert.Empty(n.Switcher!.Snapshot().Preview.Inputs);
        string Name() => n.Inputs().Single(i => i.Kind == InputKind.Browser).Name;
        Assert.Equal("スマホ（ブラウザー）", Name());
        cam.Describe("背面カメラ");
        Assert.Equal("スマホ 背面カメラ（ブラウザー）", Name());
        Assert.Equal($"{n.Profile.Name} T1（この端末）", n.Inputs()[0].Name);
        Assert.Equal($"{n.Profile.Name} T1", new RemoteBridge(n).Inputs()[0].Name); // on a phone "this device" is the phone
    }

    [Fact]
    public async Task Order_of_the_list_is_kept_and_the_used_cameras_follow_it()
    {
        List<string> saved;
        var phone = LanCameraNode.BrowserInputRef("one");
        await using (var n = await StartAsync(p => p with { AutoUseReceived = false }))
        {
            var (a, b) = (n.LocalInput("test-1"), n.LocalInput("test-2"));
            InputRef[] Listed() => [.. n.Inputs().Select(i => i.Input)];
            using var cam = n.OpenBrowserCamera("one", "スマホ", () => { })!;
            Assert.Equal([a, b, phone], Listed());
            Use(n, a);
            Use(n, b);
            await Until(() => Program(n).SequenceEqual([a, b]), "both used");
            Assert.True(n.MoveInput(phone, a)); // not used: the output stays
            Assert.Equal([phone, a, b], Listed());
            Assert.Equal([a, b], n.Switcher!.Snapshot().Preview.Inputs);
            Assert.True(n.MoveInput(b, a));
            Assert.Equal([phone, b, a], Listed());
            await Until(() => Program(n).SequenceEqual([b, a]), "places follow");
            Assert.True(n.MoveInput(phone, null));
            Assert.Equal([b, a, phone], Listed());
            Assert.False(n.MoveInput(new InputRef("nobody", "x"), a));
            Assert.False(n.MoveInput(a, new InputRef("nobody", "x")));
            Assert.Equal([b, a, phone], Listed());
            saved = n.Profile.InputOrder;
        }
        await using (var n = await StartAsync(p => p with { AutoUseReceived = false, InputOrder = saved }))
        {
            var (a, b) = (n.LocalInput("test-1"), n.LocalInput("test-2"));
            Assert.Equal([b, a], n.Inputs().Select(i => i.Input)); // the phone is away
            Assert.True(n.MoveInput(a, b));
            using var cam = n.OpenBrowserCamera("one", "スマホ", () => { })!;
            using var other = n.OpenBrowserCamera("two", "別のスマホ", () => { })!;
            Assert.Equal([a, b, phone, LanCameraNode.BrowserInputRef("two")], n.Inputs().Select(i => i.Input)); // back in its place, a new one at the end
        }
    }

    [Fact]
    public async Task Used_cameras_are_listed_by_number_and_keep_their_names_over_a_restart()
    {
        var phone = LanCameraNode.BrowserInputRef("one");
        await using (var n = await StartAsync(p => p with { AutoUseReceived = false }))
        {
            var (a, b) = (n.LocalInput("test-1"), n.LocalInput("test-2"));
            using var cam = n.OpenBrowserCamera("one", "会社のiPhone", () => { })!;
            cam.Describe("背面カメラ");
            Use(n, phone);
            Use(n, a);
            // The places of used cameras are filled by number; the unused one between them stays.
            Assert.Equal([phone, b, a], n.Inputs().Select(i => i.Input));
            Assert.True(n.MoveInput(b, phone)); // as seen in the list
            Assert.Equal([b, phone, a], n.Inputs().Select(i => i.Input));
            Assert.Equal([phone, a], n.Switcher!.Snapshot().Preview.Inputs);
        }
        await using (var n = await StartAsync(p => p with { AutoUseReceived = false }))
        {
            Assert.Equal("会社のiPhone 背面カメラ（ブラウザー）", n.Inputs().Single(i => i.Input == phone).Name);
            using var cam = n.OpenBrowserCamera("one", "会社のiPhone", () => { })!;
            cam.Dispose(); // gone again before it told its camera
            Assert.Equal("会社のiPhone 背面カメラ（ブラウザー）", n.Inputs().Single(i => i.Input == phone).Name);
        }
    }

    [Fact]
    public async Task Browser_camera_joins_the_output_is_never_offered_and_reconnects_into_its_place()
    {
        await using var n = await StartAsync();
        var own = n.LocalInput("test-1");
        Use(n, own);
        await Until(() => Program(n).Length == 1, "own camera");
        var input = LanCameraNode.BrowserInputRef("one");
        var first = n.OpenBrowserCamera("one", "スマホ", () => { })!;
        first.PushJpeg(Picture());
        await Until(() => { first.PushJpeg(Picture()); return Program(n).SequenceEqual([own, input]); }, "side by side");
        using (var f = n.AcquireView(input, 0, out _))
        {
            Assert.True(f!.IsDerived);
            Assert.False(f.IsSendableOrigin);
        }
        Assert.DoesNotContain(n.AdvertisedInputs(), i => i.Key.Contains("browser", StringComparison.Ordinal) || i.Key == "camera");
        // Damaged data is dropped without harm.
        first.PushJpeg([0xFF, 0xD8, 1, 2, 3]);
        first.PushH264([0, 0, 0, 1, 0x65, 1, 2, 3], true);

        first.Dispose();
        await Until(() => !n.Composition!.IsReady(input), "waiting");
        Assert.Equal([own, input], Program(n));
        Assert.True(n.Composition!.IsReady(own));
        var second = n.OpenBrowserCamera("one", "スマホ", () => { })!;
        first.PushJpeg(Picture()); // a late message of the old connection
        Assert.False(n.BrowserInputs()[0].Receiving);
        second.PushJpeg(Picture());
        await Until(() => n.Composition.IsReady(input), "back");
        n.RemoveBrowser("one");
        await Until(() => Program(n).SequenceEqual([own]), "unregistered browser leaves");
        second.PushJpeg(Picture());
        second.Dispose();
        Assert.Empty(n.BrowserInputs());
    }

    [Fact]
    public async Task Number_of_browser_cameras_is_limited()
    {
        await using var n = await StartAsync();
        var open = Enumerable.Range(0, 8).Select(i => n.OpenBrowserCamera("b" + i, "x", () => { })!).ToList();
        Assert.All(open, Assert.NotNull);
        Assert.Null(n.OpenBrowserCamera("b8", "x", () => { }));
        Assert.Equal(4, n.Switcher!.Snapshot().Preview.Inputs.Count()); // the fifth and later are only listed
        n.RemoveBrowser("b0");
        Assert.NotNull(n.OpenBrowserCamera("b8", "x", () => { }));
    }

    [Fact]
    public async Task Browser_page_is_switched_on_and_off_without_a_restart()
    {
        await using var n = await StartAsync(p => p with { RemotePort = 0 });
        await using var host = new NodeHost(n);
        await host.StartAsync();
        Assert.Null(host.Remote);
        Assert.True(await host.EnableRemoteAsync());
        var code = host.Remote!.OpenPairing(TimeSpan.FromMinutes(1));
        var link = NodeHost.RegistrationLink(Assert.Single(host.RemoteAddresses()), code.Code);
        Assert.EndsWith("/#c=" + code.Code, link, StringComparison.Ordinal);
        Assert.StartsWith("https://127.0.0.1:", link, StringComparison.Ordinal);
        Assert.True(NodeProfile.LoadOrCreate(n.ProfilePath, () => new NodeProfile()).RemoteControlEnabled);
        await host.DisableRemoteAsync();
        Assert.Null(host.Remote);
        Assert.False(NodeProfile.LoadOrCreate(n.ProfilePath, () => new NodeProfile()).RemoteControlEnabled);
    }

    [Fact]
    public void Old_settings_files_still_load()
    {
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, "profile.json");
        File.WriteAllText(path, """{ "Name": "PC", "Mode": "Dedicated", "Subscriptions": ["a/b"], "AllowedCameraKeys": ["cam-1"] }""");
        var p = NodeProfile.LoadOrCreate(path, () => new NodeProfile { Name = "lost" });
        Assert.Equal("PC", p.Name);
        Assert.Equal(["cam-1"], p.AllowedCameraKeys);
        Assert.True(p.AutoUseReceived);
        Assert.False(p.ConfirmBeforeProgram);
    }
}
