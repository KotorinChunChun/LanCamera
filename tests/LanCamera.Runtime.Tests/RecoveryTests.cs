using LanCamera.Core;
using LanCamera.Runtime.Media;
using LanCamera.Runtime.Native;
using LanCamera.Runtime.Net;
using LanCamera.Transport;

namespace LanCamera.Runtime.Tests;

public sealed class RecoveryTests
{
    [Fact]
    public void Congested_start_leaves_room_for_repair_only_during_the_low_quality_hold()
    {
        Assert.Equal(400, StreamPublisher.StartupCeiling(QualityProfile.Thumb, true, TimeSpan.Zero));
        Assert.Equal(500, StreamPublisher.StartupCeiling(QualityProfile.Thumb, false, TimeSpan.Zero));
        Assert.Equal(500, StreamPublisher.StartupCeiling(QualityProfile.Thumb, true, TimeSpan.FromSeconds(20)));
        Assert.Equal(1500, StreamPublisher.StartupCeiling(QualityProfile.P540, true, TimeSpan.Zero));
    }

    [Fact]
    public void Late_render_does_not_burst_or_shift_the_next_on_time_tick()
    {
        Assert.Equal(100, PrecisePacer.Due(100, 60, 40));
        Assert.Equal(108, PrecisePacer.Due(100, 98, 40));
        Assert.Equal(140, PrecisePacer.Due(140, 112, 40));
    }

    [Fact]
    public void Low_rate_encoders_spread_periodic_keyframes_but_keep_a_bounded_interval()
    {
        var a = EncoderPool.GopFrames(640, 360, 15, 1);
        var b = EncoderPool.GopFrames(640, 360, 15, 2);
        Assert.InRange(a, 30, 45);
        Assert.InRange(b, 30, 45);
        Assert.DoesNotContain(Enumerable.Range(1, 900), i => i % a == 0 && i % b == 0);
        Assert.Equal(60, EncoderPool.GopFrames(1920, 1080, 30, 1));
    }

    [Fact]
    public void Early_downshift_coalesces_signals_and_requires_a_new_keyframe()
    {
        var recovery = new BurstRecovery();
        Assert.True(recovery.BeginDrain(TimeSpan.Zero));
        Assert.False(recovery.BeginDrain(TimeSpan.FromMilliseconds(90)));
        Assert.False(recovery.CanForward(TimeSpan.FromMilliseconds(130), true, out _));
        Assert.False(recovery.CanForward(TimeSpan.FromMilliseconds(180), false, out var request));
        Assert.True(request);
        Assert.True(recovery.CanForward(TimeSpan.FromMilliseconds(210), true, out _));
        Assert.False(recovery.BeginDrain(TimeSpan.FromMilliseconds(500)));
    }

    [Fact]
    public void Late_loss_from_previous_quality_does_not_interrupt_new_idr()
    {
        var recovery = new BurstRecovery();
        recovery.LowerQualityStarted(TimeSpan.Zero);
        Assert.True(recovery.IgnorePreviousRate(TimeSpan.FromMilliseconds(599)));
        Assert.False(recovery.IgnorePreviousRate(TimeSpan.FromMilliseconds(600)));
        var report = new ReceiverReport(.75, 100, TimeSpan.Zero, 500000, null, 155, 8, 1);
        Assert.False(recovery.Observe(report, TimeSpan.FromMilliseconds(350)));
        Assert.False(recovery.Observe(report, TimeSpan.FromMilliseconds(620)));
        Assert.True(recovery.Observe(report with { CumulativeLost = 140 }, TimeSpan.FromMilliseconds(810)));
    }

    [Fact]
    public void First_report_after_blackout_does_not_pause_the_fresh_keyframe()
    {
        var recovery = new BurstRecovery();
        var report = new ReceiverReport(0, 0, TimeSpan.Zero, 500000, null, 100, 8, 1);
        Assert.False(recovery.Observe(report, TimeSpan.Zero));
        Assert.False(recovery.Observe(report with { ReceivedBitrateBps = 0 }, TimeSpan.FromMilliseconds(1900)));
        var resumed = report with { FractionLost = 0.97, CumulativeLost = 500 };
        Assert.False(recovery.Observe(resumed, TimeSpan.FromSeconds(2)));
        Assert.True(recovery.CanForward(TimeSpan.FromSeconds(2), true, out _));
        Assert.True(recovery.Observe(resumed with { CumulativeLost = 600 }, TimeSpan.FromMilliseconds(2250)));
    }

    [Fact]
    public void Only_severe_bursts_drain_and_resumption_always_starts_on_a_keyframe()
    {
        var recovery = new BurstRecovery();
        static TimeSpan At(int ms) => TimeSpan.FromMilliseconds(ms);
        var report = new ReceiverReport(.65, 5, TimeSpan.Zero, 500000, null, 100, 8, 1);
        Assert.False(recovery.Observe(report, At(0))); // small absolute gap
        Assert.False(recovery.Observe(report with { FractionLost = .1, CumulativeLost = 60 }, At(250)));
        Assert.True(recovery.CanForward(At(400), false, out _));
        Assert.True(recovery.Observe(report with { CumulativeLost = 100 }, At(500)));
        Assert.False(recovery.CanForward(At(610), true, out _));
        Assert.False(recovery.CanForward(At(680), false, out var request));
        Assert.True(request);
        Assert.False(recovery.CanForward(At(730), false, out request));
        Assert.False(request);
        Assert.True(recovery.CanForward(At(800), true, out _));
        Assert.True(recovery.CanForward(At(820), false, out _));
        Assert.False(recovery.Observe(report with { CumulativeLost = 200 }, At(900)));
        Assert.False(recovery.Observe(report with { CumulativeLost = 200 }, At(4000)));
        Assert.True(recovery.Observe(report with { CumulativeLost = 250 }, At(4250)));
        Assert.True(recovery.CanForward(At(4500), true, out _));
    }

    [Fact]
    public void Capture_faults_clear_the_last_image_and_resume_on_a_new_frame()
    {
        using var source = new LocalSource(new LocalSourceDescriptor("a", InputOrigin.PhysicalCamera,
            CameraKind.Physical, "test", true), "test", null, _ => throw new InvalidOperationException());
        using var generator = new TestPatternGenerator(640, 360, 30, 22, 123, "sample", false);
        var seq = 0;
        foreach (var fault in new[] { LocalSourceStatus.InUse, LocalSourceStatus.AccessDenied,
                     LocalSourceStatus.Removed, LocalSourceStatus.Failed })
        {
            using var image = generator.Render(++seq);
            source.OnFrame(image);
            Assert.Equal(LocalSourceStatus.Running, source.Status);
            using var live = source.AcquireLatest();
            Assert.Equal(image.Sequence, live!.Sequence);
            source.OnStatus(fault);
            Assert.Equal(fault, source.Status);
            Assert.Null(source.AcquireLatest());
            Assert.Equal(0, source.LastFrameTimestamp);
        }
        using var fresh = generator.Render(++seq);
        source.OnFrame(fresh);
        Assert.Equal(LocalSourceStatus.Running, source.Status);
    }

    [Fact]
    public async Task Repeated_native_failures_rebuild_the_compositor_and_resume_on_software()
    {
        var input = new InputRef("test", "first");
        var scene = new Scene("one", "single", LayoutKind.Single, Layouts.Build(LayoutKind.Single, [input]), Transition.Cut);
        using var manager = new LocalSourceManager(true, [], 200);
        var source = manager.AddTestSource(new TestSourceSpec(1, 640, 360, 30, 22, "first"));
        using var lease = source.Acquire();
        using var engine = new CompositionEngine(new Switcher(scene, null, _ => true),
            new CompositionOptions { OutputChannel = null, DefaultWidth = 640, DefaultHeight = 360 });
        engine.RegisterFeed(input, source);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int ticks = 0;
        engine.ProgramFrame += frame =>
        {
            if (++ticks <= 4) throw new NativeMediaException("simulated", unchecked((int)0x887A0005), "device removed");
            if (ticks > 6 && frame.ReadMeter() is { Valid: true, SourceTag: 22 }) ready.TrySetResult();
        };
        engine.Start();
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.False(engine.Stats().GpuHardware);
        Assert.Null(engine.LastError);
    }

    /// <summary>Closing the window detaches the monitors while the render thread is about to use them.</summary>
    [Fact]
    public async Task Monitors_can_be_detached_while_a_frame_is_rendered()
    {
        using var engine = new CompositionEngine(new Switcher(new Scene("none", "none", LayoutKind.Single, [], Transition.Cut), null, _ => true),
            new CompositionOptions { OutputChannel = null, DefaultWidth = 640, DefaultHeight = 360 });
        long pictures = 0;
        void Count(MonitorImage _) => Interlocked.Increment(ref pictures);
        engine.Start();
        await Task.Run(() =>
        {
            var end = System.Diagnostics.Stopwatch.StartNew();
            while (end.ElapsedMilliseconds < 2000)
            {
                engine.PreviewMonitor += Count;
                engine.ProgramMonitor += Count;
                engine.PreviewMonitor -= Count;
                engine.ProgramMonitor -= Count;
            }
        });
        var frames = engine.Stats().ProgramFrames;
        await Task.Delay(500);
        Assert.True(engine.Stats().ProgramFrames > frames); // the render thread is alive
        Assert.True(Interlocked.Read(ref pictures) > 0);
    }
}
