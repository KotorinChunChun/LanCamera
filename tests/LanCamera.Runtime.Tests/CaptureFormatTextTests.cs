using LanCamera.Runtime.Native;

namespace LanCamera.Runtime.Tests;

/// <summary>Display text of the native format choice (the decision itself is tested natively in format_choice.*).</summary>
public class CaptureFormatTextTests
{
    [Theory]
    [InlineData(CaptureFormatReason.Uhd, 3840, 2160, 30.0, 60.0, "4K を優先して 4K 30fps で取得")]
    [InlineData(CaptureFormatReason.FhdUhdLowRate, 1920, 1080, 30.0, 15.0, "4K は 15fps のみのため 1080p 30fps で取得")]
    [InlineData(CaptureFormatReason.FhdNoUhd, 1920, 1080, 30000.0 / 1001, 0.0, "4K 非対応のため 1080p 29.97fps で取得")]
    [InlineData(CaptureFormatReason.Fallback, 3840, 2160, 15.0, 15.0, "4K は 15fps のみのため 4K 15fps で取得")]
    [InlineData(CaptureFormatReason.Fallback, 1280, 720, 30.0, 15.0, "4K は 15fps のみのため 1280×720 30fps で取得")]
    [InlineData(CaptureFormatReason.Fallback, 640, 480, 30.0, 0.0, "4K・1080p30 非対応のため 640×480 30fps で取得")]
    [InlineData(CaptureFormatReason.Explicit, 1280, 720, 10000000.0 / 333333, 0.0, "指定形式 1280×720 30fps で取得")]
    [InlineData(CaptureFormatReason.None, 0, 0, 0.0, 0.0, "取得できる形式がありません")]
    public void Reason_text(CaptureFormatReason reason, int w, int h, double fps, double uhdBest, string expected)
        => Assert.Equal(expected, CaptureFormatText.Reason(reason, w, h, fps, uhdBest, w, h));

    [Fact]
    public void Smaller_delivered_size_is_reported_not_counted_as_4k()
    {
        var text = CaptureFormatText.Reason(CaptureFormatReason.Uhd, 3840, 2160, 30, 30, 1920, 1080);
        Assert.Equal("4K を優先して 4K 30fps で取得（実際の入力は 1920×1080）", text);
    }

    [Fact]
    public void Summary_lists_sizes_largest_first_with_best_rate()
    {
        CaptureFormat F(string cc, int w, int h, int num, int den = 1) => new(0, cc, w, h, num, den);
        var s = CaptureFormatText.Summary([F("YUY2", 640, 480, 30), F("MJPG", 3840, 2160, 15), F("YUY2", 3840, 2160, 10), F("MJPG", 1920, 1080, 30000, 1001), F("MJPG", 0, 0, 30)]);
        Assert.Equal("3840×2160@15, 1920×1080@29.97, 640×480@30", s);
        Assert.Equal("", CaptureFormatText.Summary([]));
        var many = Enumerable.Range(1, 8).Select(i => F("MJPG", 160 * i, 90 * i, 30)).ToList();
        Assert.EndsWith(" ほか2種", CaptureFormatText.Summary(many));
    }
}
