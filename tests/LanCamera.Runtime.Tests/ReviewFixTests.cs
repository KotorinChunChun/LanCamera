using LanCamera.Core;
using LanCamera.Runtime;
using LanCamera.Runtime.Net;

namespace LanCamera.Runtime.Tests;

/// <summary>Regression tests for review R1 (program protection) and R3 (test/product output separation).</summary>
public class ReviewFixTests
{
    private static readonly InputRef A = new("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "test-1");
    private static readonly InputRef B = new("bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb", "test-1");
    private static readonly InputRef C = new("cccccccccccccccccccccccccccccccc", "test-1");

    private static Scene SceneOf(params InputRef[] inputs) =>
        new("s", "s", LayoutKind.SplitLeftRight, Layouts.Build(LayoutKind.SplitLeftRight, inputs), Transition.Cut);

    [Fact]
    public void Scene_inputs_cover_program_preview_and_transition_target()
    {
        var snap = new SwitcherSnapshot(1, SceneOf(B), 1, SceneOf(A), 1, SceneOf(C), 0.5f, Transition.DefaultFade);
        var set = LanCameraNode.SceneInputs(snap);
        Assert.Equal(new HashSet<InputRef> { A, B, C }, set);
    }

    [Fact]
    public void Recovering_browser_keeps_its_slot()
    {
        var returning = LanCameraNode.BrowserInputRef("returning");
        var snap = new SwitcherSnapshot(1, SceneOf(B), 1, SceneOf(A), 1, null, 0, null) { Recovering = [returning] };
        Assert.Contains(returning, LanCameraNode.SceneInputs(snap));
    }

    [Fact]
    public void Program_input_stays_a_scene_input_when_preview_no_longer_uses_it()
    {
        // Unticking removes the input from the explicit list and from the preview, never from program.
        var snap = new SwitcherSnapshot(2, SceneOf(B), 2, SceneOf(A, B), 1, null, 0, null);
        Assert.Contains(A, LanCameraNode.SceneInputs(snap));
    }

    [Theory]
    [InlineData("LanCamera")]
    [InlineData("lancamera")]
    [InlineData(" LanCamera ")]
    [InlineData("LanCamera.Logon.S-1-5-5-0-1")]
    public void Test_profile_never_writes_the_product_channel(string channel)
    {
        var p = new NodeProfile { TestProfile = true, OutputChannel = channel }.Validate();
        Assert.StartsWith(NodeProfile.TestOutputChannel + ".", p.OutputChannel, StringComparison.Ordinal);
        Assert.NotEqual(p.OutputChannel, new NodeProfile { TestProfile = true }.Validate().OutputChannel);
        Assert.Equal(p.OutputChannel, p.Validate().OutputChannel);
        Assert.False(p.PhysicalCamerasEnabled);
        Assert.False(p.RegisterVirtualCamera);
    }

    [Fact]
    public void Test_start_cannot_convert_existing_product_profile()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var file = Path.Combine(dir.FullName, "profile.json");
            new NodeProfile().Save(file);
            var before = File.ReadAllText(file);
            Assert.Throws<InvalidOperationException>(() => NodeProfile.LoadForStart(file, true, () => new NodeProfile()));
            Assert.Equal(before, File.ReadAllText(file));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void Test_profile_keeps_its_own_channel_and_product_profile_keeps_the_product_channel()
    {
        Assert.Equal("LanCamera.Lab.B", new NodeProfile { TestProfile = true, OutputChannel = "LanCamera.Lab.B" }.Validate().OutputChannel);
        Assert.Null(new NodeProfile { TestProfile = true, OutputChannel = null }.Validate().OutputChannel);
        Assert.Equal("LanCamera", new NodeProfile().Validate().OutputChannel);
    }

    [Fact]
    public void Motion_requires_explicit_permission_and_one_device_step()
    {
        Assert.Empty(new NodeProfile().PtzPeers);
        Assert.False(LanCameraNode.ValidMove(null));
        Assert.False(LanCameraNode.ValidMove(new("cam-1", "focus", 1)));
        Assert.False(LanCameraNode.ValidMove(new("cam-1", "pan", 7)));
        Assert.False(LanCameraNode.ValidMove(new("bad/key", "tilt", 1)));
        Assert.True(LanCameraNode.ValidMove(new("cam-1", "zoom", -1)));
    }

    [Fact]
    public void Physical_motion_cannot_overlap_or_ping_pong_between_viewers()
    {
        var gate = new MotionGate();
        var second = System.Diagnostics.Stopwatch.Frequency;
        Assert.True(gate.Enter("A", 0));
        Assert.False(gate.Enter("B", 2 * second));
        gate.Release();
        Assert.False(gate.Enter("A", second / 10));
        Assert.False(gate.Enter("B", second));
        Assert.True(gate.Enter("B", 2 * second));
    }
}
