namespace LanCamera.Core;

/// <summary>What a received input is currently used for, in priority order.</summary>
public enum InputUse
{
    Program = 0,
    Preview = 1,
    Thumbnail = 2,
    Idle = 3,
}

public sealed record QualityProfile(string Name, int Width, int Height, int Fps, int BitrateKbps)
{
    public static readonly QualityProfile P1080 = new("1080p30", 1920, 1080, 30, 6000);
    public static readonly QualityProfile P720 = new("720p30", 1280, 720, 30, 3000);
    public static readonly QualityProfile P540 = new("540p30", 960, 540, 30, 1500);
    public static readonly QualityProfile Thumb = new("360p15", 640, 360, 15, 500);

    public static readonly IReadOnlyList<QualityProfile> Ladder = [P1080, P720, P540, Thumb];

    public static QualityProfile ByName(string? name) => Ladder.FirstOrDefault(q => q.Name == name) ?? P1080;
}

public sealed record QualityRequest(InputRef Input, InputUse Use);

/// <summary>Keep the output clock running when the local decoder or compositor falls behind.</summary>
public sealed class RenderPressure
{
    private int _level;
    private TimeSpan _stable;
    private TimeSpan _hold;
    private bool _missedLastWindow;
    private TimeSpan _overloaded;
    private TimeSpan _renderPressure;
    private TimeSpan _recovery = TimeSpan.FromSeconds(12);
    private TimeSpan _sinceIncrease = TimeSpan.MaxValue;
    public RenderPressure(int processorCount = int.MaxValue)
    {
        // Avoid starting several full-resolution encoder sessions simultaneously on a constrained host.
        _level = processorCount <= 2 ? 3 : 0;
    }
    public QualityProfile Ceiling => QualityProfile.Ladder[Volatile.Read(ref _level)];

    public bool Sample(TimeSpan elapsed, long missedTicks, long overflows, bool liveWithHeadroom = true,
        bool cpuSaturated = false, bool renderLate = false, long slowTicks = 0)
    {
        if (elapsed <= TimeSpan.Zero) return false;
        _hold -= elapsed;
        if (_sinceIncrease != TimeSpan.MaxValue) _sinceIncrease += elapsed;
        _overloaded = cpuSaturated && renderLate ? _overloaded + elapsed : TimeSpan.Zero;
        // A slow tick inhibits headroom for two seconds. Three seconds of
        // continuous pressure requires another slow tick even on a busy GPU.
        _renderPressure = renderLate ? _renderPressure + elapsed : TimeSpan.Zero;
        // A single stall while a decoder starts is not sustained render pressure.
        var behind = missedTicks >= Math.Max(2, elapsed.TotalSeconds * 4) ||
            (renderLate && slowTicks >= Math.Max(2, elapsed.TotalSeconds * 6));
        var sustained = behind && _missedLastWindow;
        _missedLastWindow = behind;
        if (overflows > 0 || sustained || _overloaded >= TimeSpan.FromSeconds(1) ||
            _renderPressure >= TimeSpan.FromSeconds(3))
        {
            _stable = TimeSpan.Zero;
            if (_hold > TimeSpan.Zero || _level >= QualityProfile.Ladder.Count - 1) return false;
            _hold = TimeSpan.FromSeconds(3);
            // If raising the resolution immediately overloaded the decoder, require
            // a longer uninterrupted period of headroom before probing again.
            _recovery = TimeSpan.FromSeconds(_sinceIncrease < TimeSpan.FromSeconds(8) ? 36 : 12);
            _overloaded = TimeSpan.Zero;
            _renderPressure = TimeSpan.Zero;
            Volatile.Write(ref _level, _level + 1);
            return true;
        }
        if (_level == 0) return false;
        _stable = missedTicks > 0 || !liveWithHeadroom || cpuSaturated || renderLate ? TimeSpan.Zero : _stable + elapsed;
        if (_stable < _recovery) return false;
        _stable = TimeSpan.Zero;
        _sinceIncrease = TimeSpan.Zero;
        _recovery = TimeSpan.FromSeconds(12);
        Volatile.Write(ref _level, _level - 1);
        return true;
    }
}

/// <summary>
/// Allocates the receive bandwidth budget: program first, then preview (next scene), then thumbnails
/// (design 4). Never drops a program input below the ladder floor; lowers lower priorities first.
/// </summary>
public static class QualityPlanner
{
    public static IReadOnlyDictionary<InputRef, QualityProfile> Plan(IReadOnlyList<QualityRequest> requests, int budgetKbps, QualityProfile? max = null)
    {
        ArgumentNullException.ThrowIfNull(requests);
        max ??= QualityProfile.P1080;
        var ladder = QualityProfile.Ladder.Where(q => q.BitrateKbps <= max.BitrateKbps).ToList();
        // Each input takes the highest use requested for it.
        var uses = requests.GroupBy(r => r.Input).ToDictionary(g => g.Key, g => g.Min(r => r.Use));
        var order = uses.Where(kv => kv.Value != InputUse.Idle).OrderBy(kv => kv.Value).ThenBy(kv => kv.Key.ToString(), StringComparer.Ordinal).ToList();
        var result = new Dictionary<InputRef, QualityProfile>();
        // Start from the ideal level per use.
        var level = new Dictionary<InputRef, int>();
        foreach (var (input, use) in order)
            level[input] = use switch { InputUse.Program => 0, InputUse.Preview => ladder[0] == QualityProfile.P1080 ? 1 : 0, _ => ladder.Count - 1 };
        int Total() => level.Sum(kv => ladder[kv.Value].BitrateKbps);
        // Degrade lowest priority first until within budget.
        while (Total() > budgetKbps)
        {
            // Within one priority, lower the highest resolution first.
            var candidate = order.Where(o => level[o.Key] < ladder.Count - 1)
                .OrderByDescending(o => o.Value).ThenBy(o => level[o.Key])
                .ThenByDescending(o => o.Key.ToString(), StringComparer.Ordinal).Select(o => o.Key).FirstOrDefault();
            if (candidate == default) break;
            level[candidate]++;
        }
        foreach (var kv in level) result[kv.Key] = ladder[kv.Value];
        return result;
    }
}
