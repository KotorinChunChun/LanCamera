using LanCamera.Core;
using LanCamera.Runtime.Media;
using LanCamera.Runtime.Native;

namespace LanCamera.Runtime.Tests;

public sealed class RecoveryTests
{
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
}
