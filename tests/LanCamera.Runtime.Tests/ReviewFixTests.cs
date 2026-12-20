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
    public void Test_profile_never_writes_the_product_channel(string channel)
    {
        var p = new NodeProfile { TestProfile = true, OutputChannel = channel }.Validate();
        Assert.Equal(NodeProfile.TestOutputChannel, p.OutputChannel);
    }

    [Fact]
    public void Test_profile_keeps_its_own_channel_and_product_profile_keeps_the_product_channel()
    {
        Assert.Equal("LanCamera.Lab.B", new NodeProfile { TestProfile = true, OutputChannel = "LanCamera.Lab.B" }.Validate().OutputChannel);
        Assert.Null(new NodeProfile { TestProfile = true, OutputChannel = null }.Validate().OutputChannel);
        Assert.Equal("LanCamera", new NodeProfile().Validate().OutputChannel);
    }

    [Fact]
    public void Default_mode_is_shared()
    {
        Assert.Equal(OperatingMode.Shared, new NodeProfile().Mode);
    }
}
