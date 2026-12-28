using LanCamera.Core;
using LanCamera.Runtime.Net;

namespace LanCamera.Runtime.Tests;

/// <summary>v0.1.9: the program of a receiver goes to a display PC and nowhere else. Loopback test profile only.</summary>
public sealed class DisplayTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "lcm-display-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private async Task<LanCameraNode> StartAsync(string name, NodeRole role = NodeRole.Both)
    {
        var profile = new NodeProfile
        {
            Name = name, TestProfile = true, ControlPort = 0, MediaPort = 0, OutputChannel = null, RegisterVirtualCamera = false, PhysicalCamerasEnabled = false,
            DiscoveryEnabled = false, Role = role, ConfirmBeforeProgram = role == NodeRole.Display, // kept from an earlier role: has no effect there
            TestSources = [new TestSourceSettings(1, 640, 360, 30, "T1")],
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

    private static void Use(LanCameraNode n, InputRef i) => n.Switcher!.Execute(new UseInputCommand(Guid.NewGuid().ToString("N"), CommandSource.Desktop, i, true));

    [Fact]
    public async Task Screen_capture_requires_fresh_consent_and_ends_the_local_and_remote_feed()
    {
        await using var sender = await StartAsync("share");
        await using var receiver = await StartAsync("watch");
        await PairAsync(receiver, sender);
        receiver.SetReceiving(sender.Identity.DeviceId, true);
        using var screen = sender.BeginScreenInput();
        var id = screen.Input;
        Assert.Throws<InvalidOperationException>(() => sender.BeginScreenInput());
        Assert.False(sender.Sources.Sendable(id.CameraKey)!.Allowed);
        Assert.Throws<ArgumentException>(() => screen.Push(new byte[8], 640 * 4, 640, 360));
        var pixels = new byte[641 * 361 * 4];
        screen.Push(pixels, 641 * 4, 641, 361);
        using (var picture = screen.Source.AcquireLatest())
        {
            Assert.NotNull(picture);
            Assert.Equal((640, 360), (picture.Width, picture.Height));
            Assert.True(picture.IsScreenFrame);
            Assert.False(picture.IsSendableOrigin); // not a physical camera
        }
        Use(sender, id);
        await Until(() => sender.Switcher!.Snapshot().Program.Inputs.Contains(id), "local program");
        Assert.DoesNotContain(sender.AdvertisedInputs(), i => i.Key == id.CameraKey);
        sender.SetCameraAllowed(id.CameraKey, true);
        Assert.DoesNotContain(id.CameraKey, sender.Profile.AllowedCameraKeys);
        await Until(() => receiver.Peers().Any(p => p.Inputs.Any(i => i.Key == id.CameraKey)), "screen advertised");
        receiver.SetWanted([id, sender.LocalInput("test-1")]);
        for (int k = 0; k < 180 && !receiver.RemoteInputs().Any(r => r.Input == id && r.Frames > 3); k++)
        {
            screen.Push(pixels, 641 * 4, 641, 361);
            await Task.Delay(33);
        }
        Assert.Contains(receiver.RemoteInputs(), r => r.Input == id && r.Frames > 3);
        Assert.DoesNotContain(receiver.AdvertisedInputs(), i => i.Key == id.CameraKey);
        Assert.Contains(sender.Subscriptions.Snapshot(), sub => sub.CameraKey == id.CameraKey);
        sender.SetCameraAllowed(id.CameraKey, false);
        await Until(() => sender.Subscriptions.Snapshot().All(sub => sub.CameraKey != id.CameraKey), "screen subscription revoked");
        await Until(() => receiver.RemoteInputs().Any(r => r.Input.CameraKey == "test-1" && r.Receiving), "other camera still live");
        Assert.False(sender.Sources.Sendable(id.CameraKey)!.Allowed);
        screen.Dispose();
        screen.Push(pixels, 641 * 4, 641, 361); // in-flight copy at the instant of cancellation
        Assert.Null(screen.Source.AcquireLatest());
        Assert.Null(sender.Sources.Find(id.CameraKey));
        Assert.DoesNotContain(id, sender.Switcher!.Snapshot().Program.Inputs);
        Assert.DoesNotContain(id, sender.Switcher.Snapshot().Preview.Inputs);
        using var second = sender.BeginScreenInput();
        Assert.NotEqual(id, second.Input);
        Assert.False(sender.Sources.Sendable(second.Input.CameraKey)!.Allowed);
    }

    [Fact]
    public async Task The_program_goes_to_a_permitted_display_and_stops_with_the_permission_the_sending_or_the_receiver()
    {
        await using var display = await StartAsync("display", NodeRole.Display);
        Assert.Throws<InvalidOperationException>(() => display.BeginScreenInput());
        Assert.Empty(display.Sources.Sources); // no camera, not even a test one
        Assert.Null(display.Relay);
        Assert.Contains("登録されていません", display.Display()!.Problem, StringComparison.Ordinal);
        await using (var receiver = await StartAsync("receiver"))
        {
            var id = display.Identity.DeviceId;
            Use(receiver, receiver.LocalInput("test-1"));
            await PairAsync(display, receiver);
            await Until(() => receiver.Peers()[0].Role == nameof(NodeRole.Display), "role known");
            await Task.Delay(700);
            Assert.Equal(0, receiver.Subscriptions.Count); // registered, but not permitted
            Assert.Contains("本番の映像を送る", display.Display()!.Problem, StringComparison.Ordinal);
            Assert.Empty(receiver.Peers()[0].Inputs);

            receiver.SetProgramPeer(id, true);
            await Until(() => display.Display()!.Live, "live");
            Assert.Matches(@"^\d+p(（.+のため下げています）)?$", display.Display()!.Quality);
            Assert.Equal(receiver.Identity.DeviceId, display.DisplaySource);
            Assert.Equal(LanCameraNode.ProgramKey, Assert.Single(receiver.Subscriptions.Snapshot()).CameraKey);
            var shown = new InputRef(receiver.Identity.DeviceId, LanCameraNode.ProgramKey);
            await Until(() => display.Switcher!.Snapshot().Program.Inputs.SequenceEqual([shown]), "shown");
            using (var f = display.AcquireView(shown, 0, out _)) Assert.NotNull(f);
            Assert.DoesNotContain(display.Peers()[0].Inputs, i => i.Key == LanCameraNode.ProgramKey); // never listed as a camera

            receiver.StopAllSending();
            await Until(() => receiver.Subscriptions.Count == 0 && !display.Display()!.Live, "sending stopped");
            using (var f = display.AcquireView(shown, 0, out _)) Assert.Null(f); // no last picture
            receiver.ResumeSending();
            await Until(() => display.Display()!.Live, "again");

            receiver.SetProgramPeer(id, false);
            await Until(() => receiver.Subscriptions.Count == 0 && !display.Display()!.Live, "no longer permitted");
            receiver.SetProgramPeer(id, true);
            await Until(() => display.Display()!.Live, "permitted again");
        }
        await Until(() => display.Display() is { Live: false, Problem: "接続していません" }, "receiver gone");
        await using (var again = await StartAsync("receiver")) // the permission and the choice are kept
        {
            Use(again, again.LocalInput("test-1"));
            await Until(() => display.Display()!.Live, "back by itself");
            Assert.True(again.RevokePeer(display.Identity.DeviceId));
            Assert.Empty(again.Profile.ProgramPeers);
            Assert.Equal(0, again.Subscriptions.Count);
        }
    }

    [Fact]
    public async Task Only_a_display_gets_the_program_and_a_display_gives_nothing()
    {
        await using var receiver = await StartAsync("receiver");
        await using var other = await StartAsync("other");
        await using var display = await StartAsync("display", NodeRole.Display);
        await PairAsync(other, receiver);
        await PairAsync(display, receiver);
        await PairAsync(other, display);
        Use(receiver, receiver.LocalInput("test-1"));
        receiver.SetProgramPeer(other.Identity.DeviceId, true); // even when switched on for a PC that is no display
        receiver.SetProgramPeer(display.Identity.DeviceId, true);
        await Until(() => display.Display()!.Live, "live");
        other.SetReceiving(receiver.Identity.DeviceId, true);
        other.SetReceiving(display.Identity.DeviceId, true);
        Use(other, new InputRef(receiver.Identity.DeviceId, LanCameraNode.ProgramKey)); // asked for by hand
        Use(other, new InputRef(display.Identity.DeviceId, LanCameraNode.ProgramKey));
        Use(other, new InputRef(receiver.Identity.DeviceId, "test-1"));
        await Until(() => receiver.Subscriptions.Snapshot().Any(s => s.SubscriberDeviceId == other.Identity.DeviceId), "an ordinary camera still goes");
        await Task.Delay(1000);
        Assert.DoesNotContain(receiver.Subscriptions.Snapshot(), s => s.SubscriberDeviceId == other.Identity.DeviceId && s.CameraKey == LanCameraNode.ProgramKey);
        Assert.Equal(0, display.Subscriptions.Count);
        Assert.Empty(display.AdvertisedInputs());
        // The display itself takes only the program, whatever it is told to use.
        display.SetReceiving(receiver.Identity.DeviceId, true);
        Use(display, new InputRef(receiver.Identity.DeviceId, "test-1"));
        await Task.Delay(1000);
        Assert.All(receiver.Subscriptions.Snapshot().Where(s => s.SubscriberDeviceId == display.Identity.DeviceId), s => Assert.Equal(LanCameraNode.ProgramKey, s.CameraKey));
    }

    [Fact]
    public async Task A_new_name_reaches_the_connected_pc_and_is_kept_and_a_scene_can_be_renamed()
    {
        await using var other = await StartAsync("other");
        await using (var pc = await StartAsync("pc"))
        {
            await PairAsync(pc, other);
            await Until(() => other.Peers() is [{ Connected: true }], "connected");
            Assert.False(pc.Rename(" \n "));
            Assert.Equal("pc", pc.Profile.Name);
            Assert.True(pc.Rename(" 会議室\nPC "));
            await Until(() => other.Peers()[0].Name == "会議室PC", "told");
            Assert.True(other.Peers()[0].Connected);
            Assert.Equal("会議室PC", pc.Identity.DisplayName);

            Assert.Null(pc.NewSceneName());
            Use(pc, pc.LocalInput("test-1"));
            Assert.Equal("会議室PC T1", pc.NewSceneName());
            pc.Switcher!.Execute(new SavePreviewCommand("save", CommandSource.Desktop, "s1", "T1"));
            Assert.True(pc.RenameScene("s1", "開始"));
            Assert.False(pc.RenameScene("s1", "  "));
            Assert.False(pc.RenameScene("none", "x"));
            Assert.Equal("開始", Assert.Single(pc.Scenes.Scenes).Name);
            Assert.Single(pc.Scenes.Scenes[0].Layers);
        }
        Assert.Equal("会議室PC", NodeProfile.LoadOrCreate(Path.Combine(_dir, "pc", "profile.json"), () => throw new InvalidOperationException()).Name);
        Assert.Equal("会議室PC", other.Trust.Peers[0].DisplayName);
    }

    [Fact]
    public async Task The_program_for_a_full_screen_has_the_size_and_rate_of_the_output()
    {
        await using var node = await StartAsync("pc");
        Use(node, node.LocalInput("test-1"));
        var (small, large) = (0, 0);
        node.Composition!.ProgramMonitor += image =>
        {
            if (image is { Width: 640, Height: 360 }) Interlocked.Increment(ref small);
            else if (image is { Width: 1920, Height: 1080 } && image.Bgra.Length == 1920 * 1080 * 4) Interlocked.Increment(ref large);
        };
        await Until(() => Volatile.Read(ref small) > 5, "small");
        Assert.Equal(0, large);
        node.Composition.LargeMonitor = true;
        await Until(() => Volatile.Read(ref large) > 30, "large");
        node.Composition.LargeMonitor = false;
        await Task.Delay(200);
        var before = Volatile.Read(ref small);
        await Until(() => Volatile.Read(ref small) > before + 5, "small again");
    }

    [Fact]
    public void The_shown_code_follows_the_sharepoint_setting_until_it_is_chosen()
    {
        var p = new NodeProfile { Name = "a", TestProfile = true };
        Assert.Equal(JoinQr.Lan, p.ShownJoinQr);
        Assert.Equal(JoinQr.SharePoint, (p with { SharePointEnabled = true }).ShownJoinQr);
        Assert.Equal(JoinQr.Lan, (p with { SharePointEnabled = true, JoinQr = JoinQr.Lan }).ShownJoinQr);
        Assert.Equal(JoinQr.Lan, (p with { JoinQr = JoinQr.SharePoint }).ShownJoinQr); // nothing to show for SharePoint
        Assert.Null((p with { SharePointEnabled = true, JoinQrOff = true }).ShownJoinQr);
    }
}
