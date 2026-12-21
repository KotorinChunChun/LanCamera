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
        Assert.Equal("スマホ（ブラウザー）", n.Inputs().Single(i => i.Kind == InputKind.Browser).Name);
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
