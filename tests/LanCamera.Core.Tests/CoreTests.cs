using LanCamera.Core;

namespace LanCamera.Core.Tests;

internal sealed class ManualTime : TimeProvider
{
    private long _ticks = 1_000_000;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => _ticks;
    public void Advance(TimeSpan d) => _ticks += d.Ticks;
}

public class SendPolicyTests
{
    private static LocalSourceDescriptor Src(InputOrigin o, CameraKind k = CameraKind.Physical, bool allowed = true, string hw = "usb#vid_1&pid_2#x")
        => new("cam-1", o, k, hw, allowed);

    [Fact]
    public void Only_explicitly_allowed_local_origins_are_sendable()
    {
        Assert.True(SendPolicy.Evaluate(Src(InputOrigin.PhysicalCamera), false).Allowed);
        Assert.True(SendPolicy.Evaluate(Src(InputOrigin.TestGenerator), true).Allowed);
        Assert.False(SendPolicy.Evaluate(Src(InputOrigin.TestGenerator), false).Allowed);
        var screen = new LocalSourceDescriptor($"screen-{Guid.NewGuid():N}", InputOrigin.ScreenCapture, CameraKind.Unknown, "", false);
        Assert.False(SendPolicy.Evaluate(screen, false).Allowed);
        Assert.True(SendPolicy.Evaluate(screen with { ExplicitlyAllowed = true }, false).Allowed);
        Assert.False(SendPolicy.Evaluate(screen with { ExplicitlyAllowed = true, CameraKey = "program" }, false).Allowed);
        Assert.False(SendPolicy.Evaluate(screen with { ExplicitlyAllowed = true, Kind = CameraKind.LanCamera }, false).Allowed);
        Assert.False(SendPolicy.Evaluate(Src(InputOrigin.PhysicalCamera, allowed: false), true).Allowed);
        Assert.False(SendPolicy.Evaluate(Src(InputOrigin.PhysicalCamera, hw: ""), true).Allowed);
        foreach (var o in new[] { InputOrigin.Decoded, InputOrigin.Composited, InputOrigin.VirtualCameraOutput, InputOrigin.Unknown })
            Assert.False(SendPolicy.Evaluate(Src(o), true).Allowed);
        foreach (var k in new[] { CameraKind.Virtual, CameraKind.LanCamera, CameraKind.Redirected, CameraKind.Unknown })
            Assert.False(SendPolicy.Evaluate(Src(InputOrigin.PhysicalCamera, k), true).Allowed);
    }

    [Fact]
    public void Camera_keys_are_hardware_based_and_distinct_for_identical_models()
    {
        var a = CameraKeys.ForPhysical(@"usb#vid_1e4e&pid_0103&mi_00#6&261061c2&0&0000");
        var b = CameraKeys.ForPhysical(@"usb#vid_1e4e&pid_0103&mi_00#6&261061c2&0&0001");
        Assert.NotEqual(a, b);
        Assert.Equal(a, CameraKeys.ForPhysical(@"USB#VID_1E4E&PID_0103&MI_00#6&261061C2&0&0000"));
        Assert.False(CameraKeys.IsTestKey(a));
        Assert.True(CameraKeys.IsTestKey(CameraKeys.ForTest(2)));
    }

    [Fact]
    public void InputRef_roundtrip()
    {
        var r = new InputRef("abc", "cam-1");
        Assert.True(InputRef.TryParse(r.ToString(), out var p));
        Assert.Equal(r, p);
        Assert.False(InputRef.TryParse("nocamera", out _));
        Assert.False(InputRef.TryParse("x/", out _));
    }
}

public class SubscriptionRegistryTests
{
    private static SendDecision? Sendable(string key) => key switch
    {
        "cam-ok" => SendDecision.Ok,
        "cam-recv" => SendDecision.Deny("received-video"),
        _ => null,
    };

    [Fact]
    public void Self_subscription_and_unsendable_inputs_are_rejected()
    {
        var reg = new SubscriptionRegistry("self");
        Assert.Equal(SubscribeStatus.RejectedSelf, reg.Subscribe("SELF", "cam-ok", "q", Sendable, true, DateTimeOffset.UtcNow).Status);
        Assert.Equal(SubscribeStatus.RejectedNotSendable, reg.Subscribe("peer", "cam-recv", "q", Sendable, true, DateTimeOffset.UtcNow).Status);
        Assert.Equal(SubscribeStatus.RejectedUnknownInput, reg.Subscribe("peer", "cam-x", "q", Sendable, true, DateTimeOffset.UtcNow).Status);
        Assert.Equal(SubscribeStatus.RejectedNotPermitted, reg.Subscribe("peer", "cam-ok", "q", Sendable, false, DateTimeOffset.UtcNow).Status);
        Assert.Equal(0, reg.Count);
    }

    [Fact]
    public void Resubscribe_replaces_and_old_generation_becomes_invalid()
    {
        var reg = new SubscriptionRegistry("self");
        var ended = new List<Subscription>();
        reg.Ended += ended.Add;
        var first = reg.Subscribe("peer", "cam-ok", "q", Sendable, true, DateTimeOffset.UtcNow).Subscription!;
        for (var i = 0; i < 50; i++) reg.Subscribe("peer", "cam-ok", "q", Sendable, true, DateTimeOffset.UtcNow);
        var last = reg.Snapshot().Single();
        Assert.Equal(1, reg.Count);
        Assert.False(reg.IsCurrent("peer", "cam-ok", first.Generation));
        Assert.True(reg.IsCurrent("peer", "cam-ok", last.Generation));
        Assert.Equal(50, ended.Count);
        // Unsubscribe with a stale generation does nothing.
        Assert.False(reg.Unsubscribe("peer", "cam-ok", first.Generation));
        Assert.True(reg.Unsubscribe("peer", "cam-ok", last.Generation));
        Assert.Equal(0, reg.Count);
    }

    [Fact]
    public void Remove_subscriber_and_input_end_subscriptions()
    {
        var reg = new SubscriptionRegistry("self");
        reg.Subscribe("p1", "cam-ok", "q", Sendable, true, DateTimeOffset.UtcNow);
        reg.Subscribe("p2", "cam-ok", "q", Sendable, true, DateTimeOffset.UtcNow);
        Assert.Equal(1, reg.RemoveSubscriber("p1"));
        Assert.Equal(1, reg.RemoveInput("cam-ok"));
        Assert.Equal(0, reg.Count);
    }

    [Fact]
    public void Concurrent_resubscribe_keeps_exactly_one()
    {
        var reg = new SubscriptionRegistry("self");
        Parallel.For(0, 2000, _ => reg.Subscribe("peer", "cam-ok", "q", Sendable, true, DateTimeOffset.UtcNow));
        Assert.Equal(1, reg.Count);
    }
}

public class SceneTests
{
    private static readonly InputRef A = new("devA", "cam-1");
    private static readonly InputRef B = new("devA", "cam-2");
    private static readonly InputRef C = new("devB", "cam-3");

    [Fact]
    public void Layouts_place_inputs()
    {
        var split = Layouts.Build(LayoutKind.SplitLeftRight, [A, B]);
        Assert.Equal(2, split.Count);
        // Every layout keeps the 16:9 aspect of the source (no stretching).
        Assert.Equal(new RectF(0.5f, 0.25f, 0.5f, 0.5f), split[1].Dest);
        foreach (var k in Enum.GetValues<LayoutKind>().Where(k => k != LayoutKind.Free))
            foreach (var l in Layouts.Build(k, [A, B, C, A]))
                Assert.Equal(1f, l.Dest.W / l.Dest.H, 3);
        var pip = Layouts.Build(LayoutKind.PictureInPicture, [A, C]);
        Assert.True(pip[1].Border);
        Assert.Equal(4, Layouts.Build(LayoutKind.Grid2x2, [A, B, C, A, B]).Count);
    }

    [Fact]
    public void Store_persists_and_restores_by_id_and_sanitizes()
    {
        var dir = Path.Combine(Path.GetTempPath(), "lcm-scenes-" + Guid.NewGuid().ToString("N"));
        try
        {
            var path = Path.Combine(dir, "scenes.json");
            var store = new SceneStore(path);
            var layers = Layouts.Build(LayoutKind.SplitLeftRight, [A, C])
                .Select(l => l with { Adjust = new ColorAdjust(Brightness: 5f) }).ToList();
            store.Upsert(new Scene("s1", "ボード＋全体", LayoutKind.SplitLeftRight, layers, new Transition(TransitionKind.Fade, 99999)));
            var reloaded = new SceneStore(path);
            reloaded.Load();
            var s = reloaded.Find("s1")!;
            Assert.Equal("ボード＋全体", s.Name);
            Assert.Equal(C, s.Layers[1].Input);
            Assert.Equal(1f, s.Layers[0].Adjust.Brightness); // clamped
            Assert.Equal(5000, s.Transition.DurationMs);
            File.WriteAllText(path, "{ broken");
            var broken = new SceneStore(path);
            broken.Load();
            Assert.Empty(broken.Scenes);
            Assert.True(File.Exists(path + ".broken"));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }
}

public class SwitcherTests
{
    private static readonly InputRef P1 = new("A", "cam-1");
    private static readonly InputRef P2 = new("A", "cam-2");
    private static readonly InputRef P3 = new("B", "cam-3");

    private static Scene Single(InputRef i) => new("single-" + i.CameraKey, i.ToString(), LayoutKind.Single, Layouts.Build(LayoutKind.Single, [i]), Transition.DefaultFade);

    private static (Switcher, ManualTime, HashSet<InputRef>, SceneStore, string) Create()
    {
        var dir = Path.Combine(Path.GetTempPath(), "lcm-sw-" + Guid.NewGuid().ToString("N"));
        var store = new SceneStore(Path.Combine(dir, "scenes.json"));
        var ready = new HashSet<InputRef> { P1 };
        var time = new ManualTime();
        var sw = new Switcher(Single(P1), store, ready.Contains, time);
        return (sw, time, ready, store, dir);
    }

    [Fact]
    public void Preview_editing_never_changes_program_until_take()
    {
        var (sw, time, ready, store, dir) = Create();
        try
        {
            var programBefore = sw.Snapshot().Program;
            var board = new Scene("board", "ボード", LayoutKind.PictureInPicture, Layouts.Build(LayoutKind.PictureInPicture, [P2, P3]), Transition.DefaultFade);
            store.Upsert(board);
            for (var i = 0; i < 100; i++)
            {
                sw.Execute(new RecallSceneCommand("r" + i, CommandSource.Desktop, "board"));
                var edited = sw.Snapshot().Preview;
                edited = edited.WithLayers(edited.Layers.Select(l => l with { Adjust = new ColorAdjust(Brightness: i / 100f) }).ToList());
                sw.Execute(new SetPreviewCommand("e" + i, CommandSource.Desktop, edited));
                sw.Execute(new SavePreviewCommand("s" + i, CommandSource.Desktop, "board", "ボード"));
                time.Advance(TimeSpan.FromMilliseconds(33));
                var snap = sw.Tick();
                Assert.Same(programBefore, snap.Program);
                Assert.Null(snap.TransitionTarget);
                Assert.DoesNotContain(snap.Program.Inputs, x => x == P2 || x == P3);
            }
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Take_rejected_when_inputs_not_ready_and_program_is_kept()
    {
        var (sw, _, ready, _, dir) = Create();
        try
        {
            sw.Execute(new SetPreviewCommand("1", CommandSource.Desktop, Single(P2)));
            var r = sw.Execute(new TakeCommand("2", CommandSource.Desktop));
            Assert.Equal(CommandStatus.NotReady, r.Status);
            Assert.Equal([P2], r.MissingInputs);
            Assert.Equal(P1, sw.Snapshot().Program.Layers[0].Input);
            ready.Add(P2);
            Assert.Equal(CommandStatus.Done, sw.Execute(new TakeCommand("3", CommandSource.Desktop, Transition.Cut)).Status);
            Assert.Equal(P2, sw.Snapshot().Program.Layers[0].Input);
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [Fact]
    public void Saved_layout_survives_restart_changed_device_order_and_missing_input()
    {
        var (sw, _, ready, store, dir) = Create();
        try
        {
            var first = new Scene("duo", "左右", LayoutKind.SplitLeftRight, Layouts.Build(LayoutKind.SplitLeftRight, [P1, P2]), Transition.Cut);
            sw.Execute(new SetPreviewCommand("edit", CommandSource.Desktop, first));
            sw.Execute(new SavePreviewCommand("save", CommandSource.Desktop, "duo", "左右"));
            Assert.NotNull(store.Find("duo"));
            var restored = new SceneStore(Path.Combine(dir, "scenes.json"));
            restored.Load();
            ready.Clear();
            ready.Add(P2);
            var next = new Switcher(Single(P2), restored, ready.Contains);
            Assert.True(next.Execute(new RecallSceneCommand("recall", CommandSource.Hotkey, "duo")).Ok);
            Assert.Equal([P1, P2], next.Snapshot().Preview.Inputs);
            var missing = new TakeCommand("unknown", CommandSource.Hotkey);
            Assert.Equal(CommandStatus.NotReady, next.Execute(missing).Status);
            Assert.Equal(CommandStatus.NotReady, next.Execute(missing).Status);
            Assert.Equal([P2], next.Snapshot().Program.Inputs);
            ready.Add(P1);
            Assert.True(next.Execute(new TakeCommand("cut", CommandSource.Hotkey, Transition.Cut)).Ok);
            Assert.Equal([P1, P2], next.Snapshot().Program.Inputs);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Disconnect_during_fade_keeps_live_program_and_notifies_even_if_ui_reads_first()
    {
        var (sw, time, ready, _, dir) = Create();
        try
        {
            ready.Add(P2);
            sw.Execute(new SelectCameraCommand("sel", CommandSource.Remote, P2));
            sw.Execute(new TakeCommand("fade", CommandSource.Desktop, Transition.DefaultFade));
            var notices = 0;
            sw.StateChanged += _ => notices++;
            time.Advance(TimeSpan.FromMilliseconds(200));
            ready.Remove(P2);
            var snap = sw.Snapshot();
            Assert.Null(snap.TransitionTarget);
            Assert.Contains(P1, snap.Program.Inputs);
            Assert.Contains(P2, snap.Preview.Inputs);
            Assert.Equal(1, notices);
            ready.Add(P2);
            sw.Execute(new TakeCommand("retry", CommandSource.Hotkey, Transition.DefaultFade));
            time.Advance(TimeSpan.FromSeconds(2));
            Assert.Contains(P2, sw.Snapshot().Program.Inputs);
            sw.Tick();
            Assert.Equal(3, notices);
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [Fact]
    public void Crossfade_progresses_and_duplicate_take_is_not_reexecuted()
    {
        var (sw, time, ready, _, dir) = Create();
        try
        {
            ready.Add(P2);
            sw.Execute(new SetPreviewCommand("1", CommandSource.Desktop, Single(P2) with { Transition = new Transition(TransitionKind.Fade, 500) }));
            var take = new TakeCommand("take-1", CommandSource.Remote);
            Assert.Equal(CommandStatus.Done, sw.Execute(take).Status);
            var v = sw.Snapshot().StateVersion;
            // Re-sent request (network retry) returns the earlier result and does not restart the fade.
            Assert.Equal(CommandStatus.Duplicate, sw.Execute(take).Status);
            // A different take during the fade is rejected.
            Assert.Equal(CommandStatus.Busy, sw.Execute(new TakeCommand("take-2", CommandSource.Hotkey)).Status);
            Assert.Equal(v, sw.Snapshot().StateVersion);
            time.Advance(TimeSpan.FromMilliseconds(250));
            var mid = sw.Tick();
            Assert.InRange(mid.TransitionMix, 0.45f, 0.55f);
            Assert.Equal(P1, mid.Program.Layers[0].Input);
            Assert.Equal(P2, mid.TransitionTarget!.Layers[0].Input);
            // Changing preview during the fade does not change the fade target.
            sw.Execute(new SelectCameraCommand("sel", CommandSource.Desktop, P1));
            Assert.Equal(P2, sw.Snapshot().TransitionTarget!.Layers[0].Input);
            time.Advance(TimeSpan.FromMilliseconds(300));
            var end = sw.Tick();
            Assert.Null(end.TransitionTarget);
            Assert.Equal(P2, end.Program.Layers[0].Input);
            Assert.Equal(P1, end.Preview.Layers[0].Input);
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [Fact]
    public void Stale_state_version_is_rejected()
    {
        var (sw, _, ready, _, dir) = Create();
        try
        {
            var v = sw.Snapshot().StateVersion;
            sw.Execute(new SelectCameraCommand("a", CommandSource.Desktop, P2));
            ready.Add(P2);
            var r = sw.Execute(new TakeCommand("b", CommandSource.Remote) { ExpectedStateVersion = v });
            Assert.Equal(CommandStatus.StaleVersion, r.Status);
            Assert.Equal(P1, sw.Snapshot().Program.Layers[0].Input);
            var ok = sw.Execute(new TakeCommand("c", CommandSource.Remote, Transition.Cut) { ExpectedStateVersion = r.StateVersion });
            Assert.Equal(CommandStatus.Done, ok.Status);
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [Fact]
    public void Concurrent_takes_from_three_sources_switch_once()
    {
        var (sw, _, ready, _, dir) = Create();
        try
        {
            ready.Add(P2);
            sw.Execute(new SetPreviewCommand("p", CommandSource.Desktop, Single(P2)));
            var results = new System.Collections.Concurrent.ConcurrentBag<CommandStatus>();
            Parallel.For(0, 30, i => results.Add(sw.Execute(new TakeCommand("t" + i, (CommandSource)(i % 3))).Status));
            Assert.Equal(1, results.Count(s => s == CommandStatus.Done));
            Assert.Equal(29, results.Count(s => s == CommandStatus.Busy));
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }
}

public class HotkeyTests
{
    [Fact]
    public void Recall_and_take_are_independent_and_conflicts_are_reported()
    {
        var t = new ManualTime();
        var m = HotkeyMap.CreateDefault(["s1", "s2"], t);
        var recall = m.Resolve(new KeyGesture(KeyModifiers.Ctrl, 0x31), false)!;
        Assert.Equal(HotkeyActionKind.RecallScene, recall.Kind);
        Assert.Equal("s1", recall.SceneId);
        Assert.IsType<RecallSceneCommand>(HotkeyMap.ToCommand(recall));
        var conflict = m.TryBind(new KeyGesture(KeyModifiers.Ctrl, 0x31), new HotkeyAction(HotkeyActionKind.Cut));
        Assert.NotNull(conflict);
        // No implicit cut: Cut only exists when explicitly bound.
        Assert.DoesNotContain(m.Bindings, b => b.Action.Kind == HotkeyActionKind.Cut);
        Assert.Null(m.TryBind(new KeyGesture(KeyModifiers.Ctrl | KeyModifiers.Shift, 0x0D), new HotkeyAction(HotkeyActionKind.Cut)));
        var cut = HotkeyMap.ToCommand(m.Resolve(new KeyGesture(KeyModifiers.Ctrl | KeyModifiers.Shift, 0x0D), false)!) as TakeCommand;
        Assert.Equal(TransitionKind.Cut, cut!.Override!.Kind);
    }

    [Fact]
    public void Repeat_and_mashing_are_debounced()
    {
        var t = new ManualTime();
        var m = HotkeyMap.CreateDefault(["s1"], t);
        var take = new KeyGesture(KeyModifiers.Ctrl, 0x0D);
        Assert.NotNull(m.Resolve(take, false));
        Assert.Null(m.Resolve(take, true));
        t.Advance(TimeSpan.FromMilliseconds(50));
        Assert.Null(m.Resolve(take, false));
        t.Advance(TimeSpan.FromMilliseconds(200));
        Assert.NotNull(m.Resolve(take, false));
        Assert.Equal("Ctrl+Enter", take.ToString());
    }
}

public class PathSelectorTests
{
    private static readonly System.Net.IPEndPoint Ep = new(System.Net.IPAddress.Loopback, 1);
    private static PathCandidate C(string id, PathKind k, bool auth = true, bool breaks = false) => new(id, k, Ep, "if") { Authenticated = auth, BreaksMeetingUplink = breaks };
    private static PathMetrics M(double rtt, double loss, double kbps, double jitter = 2) => new(rtt, jitter, loss, kbps, null, DateTimeOffset.UtcNow);

    [Fact]
    public void Excludes_unauthenticated_and_meeting_breaking_paths()
    {
        var s = new PathSelector(new ManualTime());
        var d = s.Evaluate([
            (C("direct", PathKind.WiFiDirect, breaks: true), M(2, 0, 50000)),
            (C("rogue", PathKind.Wired, auth: false), M(1, 0, 90000)),
            (C("wifi", PathKind.WiFiInfrastructure), M(8, 0.01, 20000)),
        ]);
        Assert.Equal("wifi", d.Selected!.Id);
        Assert.Contains(d.Ranking, r => r.Candidate.Id == "direct" && r.Excluded == "breaks-meeting-uplink");
        Assert.Contains(d.Ranking, r => r.Candidate.Id == "rogue" && r.Excluded == "unauthenticated");
    }

    [Fact]
    public void Hysteresis_prevents_flapping_and_switches_after_dwell()
    {
        var t = new ManualTime();
        var s = new PathSelector(t);
        Assert.NotNull(s.Evaluate([(C("wifi", PathKind.WiFiInfrastructure), M(10, 0.005, 20000)), (C("mixed", PathKind.WiredWirelessMixed), M(9, 0.005, 20000))]).Selected);
        var start = s.Current!.Id;
        var other = start == "wifi" ? "mixed" : "wifi";
        // Small differences alternate: never switches.
        for (var i = 0; i < 20; i++)
        {
            t.Advance(TimeSpan.FromSeconds(1));
            var d = s.Evaluate([(C(start, PathKind.WiFiInfrastructure), M(10 + i % 2, 0.005, 20000)), (C(other, PathKind.WiredWirelessMixed), M(9, 0.004, 20000))]);
            Assert.Equal(start, d.Selected!.Id);
        }
        // Clearly better and sustained: switches only after the dwell time.
        t.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(start, s.Evaluate([(C(start, PathKind.WiFiInfrastructure), M(40, 0.05, 8000, 20)), (C(other, PathKind.WiredWirelessMixed), M(3, 0, 50000))]).Selected!.Id);
        t.Advance(TimeSpan.FromSeconds(6));
        var final = s.Evaluate([(C(start, PathKind.WiFiInfrastructure), M(40, 0.05, 8000, 20)), (C(other, PathKind.WiredWirelessMixed), M(3, 0, 50000))]);
        Assert.Equal(other, final.Selected!.Id);
        Assert.Equal("switched-better", final.Reason);
    }

    [Fact]
    public void Failing_current_path_is_replaced_immediately()
    {
        var s = new PathSelector(new ManualTime());
        s.Evaluate([(C("a", PathKind.WiFiInfrastructure), M(5, 0, 20000)), (C("b", PathKind.WiredWirelessMixed), M(15, 0, 20000))]);
        Assert.Equal("a", s.Current!.Id);
        var d = s.Evaluate([(C("a", PathKind.WiFiInfrastructure), M(5, 0.5, 20000)), (C("b", PathKind.WiredWirelessMixed), M(15, 0, 20000))]);
        Assert.Equal("b", d.Selected!.Id);
        Assert.Equal("current-failed", d.Reason);
        Assert.Null(s.Evaluate([(C("a", PathKind.WiFiInfrastructure), M(5, 0.5, 20000))]).Selected);
    }

    [Theory]
    [InlineData(LocalLinkType.WiFi, LocalLinkType.WiFi, PathKind.WiFiInfrastructure)]
    [InlineData(LocalLinkType.Ethernet, LocalLinkType.WiFi, PathKind.WiredWirelessMixed)]
    [InlineData(LocalLinkType.WiFi, LocalLinkType.Ethernet, PathKind.WiredWirelessMixed)]
    [InlineData(LocalLinkType.WiFiDirect, LocalLinkType.WiFiDirect, PathKind.WiFiDirect)]
    [InlineData(LocalLinkType.Loopback, LocalLinkType.Loopback, PathKind.Loopback)]
    public void Classifies_paths_both_directions(LocalLinkType a, LocalLinkType b, PathKind expected)
        => Assert.Equal(expected, PathSelector.Classify(a, b));
}

public class QualityPlannerTests
{
    private static readonly InputRef A = new("A", "1"), B = new("A", "2"), C = new("B", "3"), D = new("B", "4");

    [Fact]
    public void Program_keeps_full_quality_and_lower_priorities_degrade_first()
    {
        var plan = QualityPlanner.Plan([new(A, InputUse.Program), new(B, InputUse.Preview), new(C, InputUse.Thumbnail), new(D, InputUse.Thumbnail)], 8000);
        Assert.Equal(QualityProfile.P1080, plan[A]);
        Assert.True(plan.Values.Sum(q => q.BitrateKbps) <= 8000);
        Assert.True(plan[B].BitrateKbps <= QualityProfile.P720.BitrateKbps);
        Assert.Equal(QualityProfile.Thumb, plan[C]);
    }

    [Fact]
    public void Highest_use_wins_when_input_requested_twice()
    {
        var plan = QualityPlanner.Plan([new(A, InputUse.Thumbnail), new(A, InputUse.Program)], 20000);
        Assert.Equal(QualityProfile.P1080, plan[A]);
        Assert.Single(plan);
    }

    [Fact]
    public void Split_program_balances_equal_priorities_before_dropping_to_thumbnail()
    {
        var plan = QualityPlanner.Plan([new(A, InputUse.Program), new(B, InputUse.Program)], 6000);
        Assert.Equal(QualityProfile.P720, plan[A]);
        Assert.Equal(QualityProfile.P720, plan[B]);
    }

    [Fact]
    public void Very_low_budget_degrades_program_last()
    {
        var plan = QualityPlanner.Plan([new(A, InputUse.Program), new(B, InputUse.Preview)], 2500);
        Assert.Equal(QualityProfile.Thumb, plan[B]);
        Assert.True(plan[A].BitrateKbps >= QualityProfile.P540.BitrateKbps);
    }
}

public class PathEstimatorTests
{
    [Fact]
    public void Constrained_host_starts_small_but_can_reach_full_quality()
    {
        var p = new RenderPressure(2);
        Assert.Equal(QualityProfile.Thumb, p.Ceiling);
        Assert.True(p.Sample(TimeSpan.FromSeconds(12), 0, 0));
        Assert.Equal(QualityProfile.P540, p.Ceiling);
        Assert.True(p.Sample(TimeSpan.FromSeconds(12), 0, 0));
        Assert.True(p.Sample(TimeSpan.FromSeconds(12), 0, 0));
        Assert.Equal(QualityProfile.P1080, p.Ceiling);
    }

    [Fact]
    public void Idle_and_stalled_time_never_count_toward_quality_recovery()
    {
        var p = new RenderPressure(2);
        Assert.False(p.Sample(TimeSpan.FromMinutes(5), 0, 0, false));
        Assert.False(p.Sample(TimeSpan.FromSeconds(10), 0, 0));
        Assert.False(p.Sample(S, 0, 0, false));
        Assert.False(p.Sample(TimeSpan.FromSeconds(10), 0, 0));
        Assert.Equal(QualityProfile.Thumb, p.Ceiling);
        Assert.True(p.Sample(TimeSpan.FromSeconds(2), 0, 0));
    }

    [Fact]
    public void Saturation_requires_late_rendering_and_a_failed_upshift_backs_off()
    {
        var p = new RenderPressure();
        Assert.False(p.Sample(S, 0, 0, cpuSaturated: true));
        Assert.False(p.Sample(S, 0, 0, renderLate: true));
        var quarter = TimeSpan.FromMilliseconds(250);
        for (var i = 0; i < 3; ++i)
            Assert.False(p.Sample(quarter, 0, 0, cpuSaturated: true, renderLate: true));
        Assert.True(p.Sample(quarter, 0, 0, cpuSaturated: true, renderLate: true));
        Assert.Equal(QualityProfile.P720, p.Ceiling);
        Assert.False(p.Sample(TimeSpan.FromSeconds(15), 0, 0, cpuSaturated: true));
        Assert.True(p.Sample(TimeSpan.FromSeconds(12), 0, 0));
        Assert.True(p.Sample(S, 0, 1));
        Assert.False(p.Sample(TimeSpan.FromSeconds(35), 0, 0));
        Assert.True(p.Sample(S, 0, 0));
    }

    [Fact]
    public void Startup_hiccup_does_not_reconfigure_a_new_decoder()
    {
        var p = new RenderPressure();
        Assert.False(p.Sample(S, 8, 0));
        Assert.False(p.Sample(S, 0, 0));
        Assert.False(p.Sample(S, 8, 0));
        Assert.True(p.Sample(S, 8, 0));
        Assert.Equal(QualityProfile.P720, p.Ceiling);
        var plan = QualityPlanner.Plan([new(new InputRef("A", "1"), InputUse.Preview)], 6000, p.Ceiling);
        Assert.Equal(QualityProfile.P720, plan.Values.Single());
    }

    [Fact]
    public void Render_pressure_steps_down_before_program_stalls_and_recovers_one_step_at_a_time()
    {
        var p = new RenderPressure();
        Assert.False(p.Sample(S, 1, 0));
        Assert.True(p.Sample(S, 0, 1));
        Assert.Equal(QualityProfile.P720, p.Ceiling);
        Assert.False(p.Sample(S, 8, 0));
        Assert.True(p.Sample(S + S, 10, 0));
        Assert.Equal(QualityProfile.P540, p.Ceiling);
        Assert.False(p.Sample(TimeSpan.FromSeconds(10), 0, 0));
        Assert.True(p.Sample(S + S, 0, 0));
        Assert.Equal(QualityProfile.P720, p.Ceiling);
        Assert.True(p.Sample(TimeSpan.FromSeconds(12), 0, 0));
        Assert.Equal(QualityProfile.P1080, p.Ceiling);
    }

    [Fact]
    public void Capture_times_of_another_pc_are_placed_on_the_local_clock()
    {
        const long ms = 10_000, week = 7L * 24 * 3600 * 1000 * ms;
        foreach (var ahead in new[] { week, -week })
        {
            var now = 30 * 24 * 3600 * 1000L * ms;
            var clock = new CaptureClock();
            // Known offset: the real delay of 40 ms is seen.
            Assert.Equal(40 * ms, now - clock.ToLocal(now + ahead - (40 * ms), now, ahead));
            // Older peer: only the delay above the fastest frame.
            clock = new CaptureClock();
            Assert.Equal(0, now - clock.ToLocal(now + ahead - (40 * ms), now, null));
            now += 33 * ms;
            Assert.Equal(25 * ms, now - clock.ToLocal(now + ahead - (65 * ms), now, null));
            // The offset arrives later: times still only go forward, never into the future.
            now += 33 * ms;
            var a = clock.ToLocal(now + ahead - (40 * ms), now, ahead);
            var b = clock.ToLocal(now + ahead - (40 * ms), now, ahead + (5 * ms));
            Assert.True(b > a && b <= now + 1);
        }
    }

    [Fact]
    public void Queue_signal_uses_relative_time_and_rejects_spikes_and_clock_resets()
    {
        var trend = new TransitTrend();
        long t = 500000000;
        void Frame(long delayMs)
        {
            t += 333333;
            trend.Record(t, t + 800000000 + delayMs * 10000);
        }
        Frame(10); Frame(250); Frame(16);
        Assert.False(trend.Sample());
        Frame(120); Frame(130); Frame(170);
        Assert.True(trend.Sample());
        Assert.False(trend.Sample());
        t += 40000000;
        Frame(360); Frame(360); Frame(360);
        Assert.False(trend.Sample());
    }

    [Fact]
    public void Short_samples_do_not_accelerate_loss_timer_or_recovery_after_queue_pressure()
    {
        var est = new PathEstimator();
        var half = TimeSpan.FromMilliseconds(500);
        for (var i = 0; i < 3; i++) Assert.False(est.Update(half, 3000, .17, 20000));
        Assert.True(est.Update(half, 3000, .02, 20000, queueGrowing: true));
        Assert.Equal(2100, est.CapKbps);
        for (var i = 0; i < 29; i++) Assert.False(est.Update(half, 2500, 0, 20000));
        Assert.True(est.Update(half, 2500, 0, 20000));
        Assert.True(est.Update(half, 2300, .04, 20000, queueGrowing: true));
        for (var i = 0; i < 35; i++) Assert.False(est.Update(S, 1100, 0, 20000));
        Assert.True(est.Update(S, 1100, 0, 20000));
    }

    private static readonly TimeSpan S = TimeSpan.FromSeconds(1);

    [Fact]
    public void Unrecovered_video_can_reduce_the_cap_even_when_raw_loss_is_modest()
    {
        var est = new PathEstimator();
        Assert.False(est.Update(S, 5500, 0.04, 20000));
        Assert.True(est.Update(S, 5500, 0.04, 20000, unrepairedVideoLoss: true));
        Assert.Equal(4400, est.CapKbps);
        Assert.False(est.Update(S, 3000, 0.07, 20000, unrepairedVideoLoss: true));
    }

    [Fact]
    public void Clean_path_has_no_cap()
    {
        var e = new PathEstimator();
        for (var i = 0; i < 30; i++) Assert.False(e.Update(S, 15000, 0, 40000));
        Assert.Null(e.CapKbps);
    }

    [Fact]
    public void Single_lossy_second_is_ignored_but_sustained_loss_caps_below_received()
    {
        var e = new PathEstimator();
        Assert.False(e.Update(S, 3000, 0.16, 40000));
        Assert.Null(e.CapKbps);
        Assert.True(e.Update(S, 3000, 0.16, 40000));
        Assert.Equal(2400, e.CapKbps);
    }

    [Fact]
    public void Repeated_slow_draws_reduce_quality_before_the_clock_stalls()
    {
        var pressure = new RenderPressure();
        var window = TimeSpan.FromMilliseconds(250);
        Assert.False(pressure.Sample(window, 0, 0, renderLate: true, slowTicks: 3));
        Assert.False(pressure.Sample(window, 0, 0, renderLate: true));
        Assert.False(pressure.Sample(window, 0, 0, renderLate: true, slowTicks: 2));
        Assert.True(pressure.Sample(window, 0, 0, renderLate: true, slowTicks: 2));
        Assert.Equal(QualityProfile.P720, pressure.Ceiling);
    }

    [Fact]
    public void Persistent_render_pressure_is_detected_even_below_cpu_saturation()
    {
        var p = new RenderPressure();
        Assert.False(p.Sample(S + S, 1, 0, renderLate: true));
        Assert.False(p.Sample(S, 0, 0));
        Assert.False(p.Sample(S + S, 1, 0, renderLate: true));
        Assert.True(p.Sample(S, 1, 0, renderLate: true));
        Assert.Equal(QualityProfile.P720, p.Ceiling);
    }

    [Fact]
    public void Early_bandwidth_cut_holds_before_probing_again()
    {
        var e = new PathEstimator();
        Assert.True(e.Update(TimeSpan.FromMilliseconds(70), 2400, 0, 12000, queueGrowing: true, slowTrain: true));
        Assert.Equal(1680, e.CapKbps);
        Assert.False(e.Update(TimeSpan.FromSeconds(19), 1000, 0, 12000));
        Assert.True(e.Update(S, 1000, 0, 12000));
    }

    [Fact]
    public void Abrupt_collapse_reserves_room_for_simultaneous_keyframes()
    {
        var e = new PathEstimator();
        Assert.True(e.Update(TimeSpan.FromMilliseconds(250), 3000, 0.70, 12000));
        Assert.Equal(1650, e.CapKbps);
    }

    [Fact]
    public void Low_cap_after_severe_loss_needs_a_longer_clean_period()
    {
        var e = new PathEstimator();
        Assert.True(e.Update(S, 2500, 0.5, 12000));
        Assert.False(e.Update(TimeSpan.FromSeconds(19), 1000, 0, 12000));
        Assert.True(e.Update(S, 1000, 0, 12000));
        Assert.Equal(3000, e.CapKbps);
    }

    [Fact]
    public void Severe_loss_caps_immediately_then_holds_before_lowering_again()
    {
        var e = new PathEstimator();
        Assert.True(e.Update(S, 3000, 0.5, 40000));
        Assert.Equal(2400, e.CapKbps);
        Assert.False(e.Update(S, 2900, 0.5, 40000)); // hold
        Assert.False(e.Update(S, 2900, 0.5, 40000));
        Assert.True(e.Update(S, 2900, 0.5, 40000));
        Assert.Equal(2320, e.CapKbps);
    }

    [Fact]
    public void Random_loss_that_nack_repairs_does_not_cap()
    {
        var e = new PathEstimator();
        for (var i = 0; i < 30; i++) Assert.False(e.Update(S, 12000, 0.10, 40000));
        Assert.Null(e.CapKbps);
    }

    [Fact]
    public void Cap_never_goes_below_floor()
    {
        var e = new PathEstimator();
        for (var i = 0; i < 60; i++) e.Update(S, 100, 0.9, 40000);
        Assert.Equal(PathEstimator.FloorKbps, e.CapKbps);
    }

    [Fact]
    public void Clean_period_relaxes_cap_slowly_and_removes_it_at_budget()
    {
        var e = new PathEstimator();
        e.Update(S, 10000, 0.5, 12000);
        Assert.Equal(8000, e.CapKbps);
        for (var i = 0; i < 7; i++) Assert.False(e.Update(S, 8000, 0, 12000));
        Assert.True(e.Update(S, 8000, 0, 12000));
        Assert.Equal(10000, e.CapKbps);
        for (var i = 0; i < 8; i++) e.Update(S, 10000, 0, 12000);
        Assert.Null(e.CapKbps);
    }

    [Fact]
    public void Congested_second_resets_clean_timer_but_light_loss_does_not()
    {
        var e = new PathEstimator();
        e.Update(S, 10000, 0.5, 20000);
        Assert.Equal(8000, e.CapKbps);
        for (var i = 0; i < 7; i++) e.Update(S, 8000, 0.03, 20000); // light Wi-Fi-like loss counts as clean
        Assert.True(e.Update(S, 8000, 0.03, 20000));
        Assert.Equal(10000, e.CapKbps);
        for (var i = 0; i < 7; i++) e.Update(S, 10000, 0, 20000);
        e.Update(S, 10000, 0.16, 20000); // one congested second (not yet a decrease)
        for (var i = 0; i < 7; i++) Assert.False(e.Update(S, 10000, 0, 20000));
        Assert.Equal(10000, e.CapKbps);
    }

    [Fact]
    public void Deep_cut_recovers_to_full_budget_within_90_seconds()
    {
        var e = new PathEstimator();
        for (var i = 0; i < 30; i++) e.Update(S, 100, 0.9, 12000);
        Assert.Equal(PathEstimator.FloorKbps, e.CapKbps);
        var seconds = 0;
        while (e.CapKbps is not null && seconds < 600) { e.Update(S, 1000, 0, 12000); seconds++; }
        Assert.Null(e.CapKbps);
        Assert.True(seconds <= 90, $"took {seconds} s");
    }
}

public sealed class NumberKeyTests
{
    [Fact]
    public void Both_rows_of_digits_name_a_place_and_nothing_else_does()
    {
        for (var key = 0; key < 256; key++)
            Assert.Equal(key is >= 0x31 and <= 0x39 ? key - 0x30 : key is >= 0x61 and <= 0x69 ? key - 0x60 : null, NumberKeys.Place(key));
    }
}
