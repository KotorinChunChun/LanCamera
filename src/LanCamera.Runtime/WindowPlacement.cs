using System.Text.Json;

namespace LanCamera.Runtime;

public readonly record struct ScreenRect(double X, double Y, double Width, double Height)
{
    public double Right => X + Width;
    public double Bottom => Y + Height;

    public double IntersectionArea(ScreenRect o)
    {
        var w = Math.Min(Right, o.Right) - Math.Max(X, o.X);
        var h = Math.Min(Bottom, o.Bottom) - Math.Max(Y, o.Y);
        return w > 0 && h > 0 ? w * h : 0;
    }
}

public sealed record ScreenInfo(string DeviceName, bool Primary, ScreenRect WorkingArea);

public sealed record WindowPlacementData(double Left, double Top, double Width, double Height, bool Maximized, string? ScreenDevice);

/// <summary>
/// Remembers window position/state. First start (or when the saved position is no longer on any screen)
/// places the window on a secondary monitor when one exists.
/// </summary>
public static class WindowPlacementStore
{
    public static WindowPlacementData? Load(string path)
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<WindowPlacementData>(File.ReadAllText(path)) : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static void Save(string path, WindowPlacementData data) => Core.AtomicFile.WriteAllText(path, JsonSerializer.Serialize(data));

    public static WindowPlacementData Resolve(WindowPlacementData? saved, IReadOnlyList<ScreenInfo> screens, double defaultWidth, double defaultHeight)
    {
        ArgumentNullException.ThrowIfNull(screens);
        if (screens.Count == 0) return new(100, 100, defaultWidth, defaultHeight, false, null);
        if (saved is not null && saved.Width >= 200 && saved.Height >= 150)
        {
            var rect = new ScreenRect(saved.Left, saved.Top, saved.Width, saved.Height);
            var best = screens.OrderByDescending(s => s.WorkingArea.IntersectionArea(rect)).First();
            // Accept if at least a usable part (title bar region) is visible.
            if (best.WorkingArea.IntersectionArea(rect) >= Math.Min(rect.Width * rect.Height * 0.25, 200 * 100))
                return saved with { ScreenDevice = best.DeviceName };
        }
        var target = screens.FirstOrDefault(s => !s.Primary) ?? screens[0];
        var wa = target.WorkingArea;
        // Remote desktop "span" mode reports two monitors as one very wide screen: use its right half as the
        // secondary monitor.
        if (screens.Count == 1 && wa.Width / wa.Height >= 2.4)
            wa = new ScreenRect(wa.X + wa.Width / 2, wa.Y, wa.Width / 2, wa.Height);
        var w = Math.Min(defaultWidth, wa.Width);
        var h = Math.Min(defaultHeight, wa.Height);
        return new(wa.X + (wa.Width - w) / 2, wa.Y + (wa.Height - h) / 2, w, h, false, target.DeviceName);
    }
}
