using System.Text.Json;
using System.Text.Json.Serialization;

namespace LanCamera.Core;

public readonly record struct RectF(float X, float Y, float W, float H)
{
    public static readonly RectF Full = new(0, 0, 1, 1);

    /// <summary>Largest centred part of this cell that shows a picture without changing its shape. Differences too
    /// small to see fill the cell. Both arguments are width / height; the cell belongs to an output of that shape.</summary>
    public RectF FitPicture(double pictureShape, double outputShape)
    {
        if (!(pictureShape > 0) || !(outputShape > 0) || W <= 0 || H <= 0) return this;
        var ratio = pictureShape / (W * outputShape / H);
        if (Math.Abs(ratio - 1) < 0.01) return this;
        var (w, h) = ratio > 1 ? (W, (float)(H / ratio)) : ((float)(W * ratio), H);
        return new RectF(X + (W - w) / 2, Y + (H - h) / 2, w, h);
    }

    public RectF Clamp()
    {
        var x = Math.Clamp(X, 0f, 1f);
        var y = Math.Clamp(Y, 0f, 1f);
        var w = Math.Clamp(W, 0f, 1f - x);
        var h = Math.Clamp(H, 0f, 1f - y);
        return w <= 0 || h <= 0 ? Full : new RectF(x, y, w, h);
    }
}

/// <summary>Per-input colour correction applied before compositing (does not touch the camera or other receivers).</summary>
public sealed record ColorAdjust(float Brightness = 0f, float Contrast = 1f, float Saturation = 1f, float Hue = 0f, float Gamma = 1f)
{
    public static readonly ColorAdjust None = new();

    public ColorAdjust Clamp() => new(
        Math.Clamp(Brightness, -1f, 1f), Math.Clamp(Contrast, 0f, 2f), Math.Clamp(Saturation, 0f, 2f),
        Math.Clamp(Hue, -180f, 180f), Math.Clamp(Gamma, 0.2f, 5f));
}

public sealed record SceneLayer(InputRef Input, RectF Source, RectF Dest, ColorAdjust Adjust, float Opacity = 1f, bool Border = false);

public enum TransitionKind
{
    Cut,
    Fade,
}

public sealed record Transition(TransitionKind Kind, int DurationMs)
{
    public static readonly Transition DefaultFade = new(TransitionKind.Fade, 500);
    public static readonly Transition Cut = new(TransitionKind.Cut, 0);

    public Transition Clamp() => Kind == TransitionKind.Cut ? Cut : new(TransitionKind.Fade, Math.Clamp(DurationMs, 50, 5000));
}

public enum LayoutKind
{
    Single,
    SplitLeftRight,
    SplitTopBottom,
    Grid2x2,
    Grid3x3,
    PictureInPicture,
    MainPlusSub,
    Free,
}

public sealed record Scene(string Id, string Name, LayoutKind Layout, IReadOnlyList<SceneLayer> Layers, Transition Transition)
{
    public IEnumerable<InputRef> Inputs => Layers.Select(l => l.Input).Distinct();

    public Scene WithLayers(IReadOnlyList<SceneLayer> layers) => this with { Layers = layers };
}

/// <summary>Builds the standard layouts; returned layers can be edited freely afterwards (Free layout).</summary>
public static class Layouts
{
    public const int MaxLayers = 16;
    public const int AutoCapacity = 4;

    /// <summary>What can be chosen, by the names shown in the window and on the controller page; null = automatic.</summary>
    public static IReadOnlyList<(LayoutKind? Kind, string Label)> Choices { get; } =
    [
        (null, "自動"), (LayoutKind.Single, "単一"), (LayoutKind.SplitLeftRight, "左右"), (LayoutKind.SplitTopBottom, "上下"),
        (LayoutKind.Grid2x2, "2×2"), (LayoutKind.PictureInPicture, "小窓"), (LayoutKind.MainPlusSub, "メイン＋サブ"),
    ];

    /// <summary>How a choice is called between the PC and the page.</summary>
    public static string IdOf(LayoutKind? kind) => kind?.ToString() ?? "auto";

    /// <summary>Automatic layout for a number of used inputs (v0.1.0 design 2).</summary>
    public static LayoutKind Auto(int count) => count switch
    {
        <= 1 => LayoutKind.Single,
        2 => LayoutKind.SplitLeftRight,
        _ => LayoutKind.Grid2x2,
    };

    public static IReadOnlyList<SceneLayer> Build(LayoutKind kind, IReadOnlyList<InputRef> inputs, IReadOnlyList<SceneLayer>? keepAdjustFrom = null)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        ColorAdjust AdjustFor(InputRef i) => keepAdjustFrom?.FirstOrDefault(l => l.Input == i)?.Adjust ?? ColorAdjust.None;
        RectF SrcFor(InputRef i) => keepAdjustFrom?.FirstOrDefault(l => l.Input == i)?.Source ?? RectF.Full;
        SceneLayer L(InputRef i, RectF d, bool border = false) => new(i, SrcFor(i), d, AdjustFor(i), 1f, border);
        var list = new List<SceneLayer>();
        switch (kind)
        {
            case LayoutKind.Single:
                if (inputs.Count > 0) list.Add(L(inputs[0], RectF.Full));
                break;
            case LayoutKind.SplitLeftRight:
                for (var i = 0; i < Math.Min(2, inputs.Count); i++) list.Add(L(inputs[i], new RectF(i * 0.5f, 0.25f, 0.5f, 0.5f)));
                break;
            case LayoutKind.SplitTopBottom:
                for (var i = 0; i < Math.Min(2, inputs.Count); i++) list.Add(L(inputs[i], new RectF(0.25f, i * 0.5f, 0.5f, 0.5f)));
                break;
            case LayoutKind.Grid2x2:
                for (var i = 0; i < Math.Min(4, inputs.Count); i++) list.Add(L(inputs[i], new RectF(i % 2 * 0.5f, i / 2 * 0.5f, 0.5f, 0.5f)));
                break;
            case LayoutKind.Grid3x3:
                for (var i = 0; i < Math.Min(9, inputs.Count); i++) list.Add(L(inputs[i], new RectF(i % 3 / 3f, i / 3 / 3f, 1 / 3f, 1 / 3f)));
                break;
            case LayoutKind.PictureInPicture:
                if (inputs.Count > 0) list.Add(L(inputs[0], RectF.Full));
                if (inputs.Count > 1) list.Add(L(inputs[1], new RectF(0.7f, 0.68f, 0.27f, 0.27f), border: true));
                break;
            case LayoutKind.MainPlusSub:
                if (inputs.Count > 0) list.Add(L(inputs[0], new RectF(0, 0.125f, 0.75f, 0.75f)));
                for (var i = 1; i < Math.Min(4, inputs.Count); i++) list.Add(L(inputs[i], new RectF(0.75f, 0.125f + (i - 1) * 0.25f, 0.25f, 0.25f)));
                break;
            case LayoutKind.Free:
                if (keepAdjustFrom is not null) list.AddRange(keepAdjustFrom.Take(MaxLayers));
                break;
        }
        return list;
    }

    public static int Capacity(LayoutKind kind) => kind switch
    {
        LayoutKind.Single => 1,
        LayoutKind.SplitLeftRight or LayoutKind.SplitTopBottom or LayoutKind.PictureInPicture => 2,
        LayoutKind.Grid2x2 or LayoutKind.MainPlusSub => 4,
        LayoutKind.Grid3x3 => 9,
        _ => MaxLayers,
    };
}

/// <summary>Persists scenes per receiving PC (JSON, atomic replace). Scenes reference inputs by id, so restore works after re-enumeration.</summary>
public sealed class SceneStore
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly string _path;
    private readonly object _gate = new();
    private List<Scene> _scenes = [];

    public SceneStore(string path)
    {
        _path = path;
    }

    public event Action? Changed;

    public IReadOnlyList<Scene> Scenes
    {
        get { lock (_gate) return [.. _scenes]; }
    }

    public void Load()
    {
        lock (_gate)
        {
            if (!File.Exists(_path)) { _scenes = []; return; }
            try
            {
                var dto = JsonSerializer.Deserialize<SceneFile>(File.ReadAllText(_path), Json);
                _scenes = dto?.Scenes?.Where(s => !string.IsNullOrEmpty(s.Id)).Select(Sanitize).ToList() ?? [];
            }
            catch (JsonException)
            {
                // Keep a copy of the broken file and start empty rather than crash.
                File.Copy(_path, _path + ".broken", true);
                _scenes = [];
            }
        }
    }

    public Scene? Find(string id)
    {
        lock (_gate) return _scenes.FirstOrDefault(s => s.Id == id);
    }

    public void Upsert(Scene scene)
    {
        ArgumentNullException.ThrowIfNull(scene);
        lock (_gate)
        {
            var s = Sanitize(scene);
            var i = _scenes.FindIndex(x => x.Id == s.Id);
            if (i >= 0) _scenes[i] = s; else _scenes.Add(s);
            SaveLocked();
        }
        Changed?.Invoke();
    }

    public bool Remove(string id)
    {
        bool removed;
        lock (_gate)
        {
            removed = _scenes.RemoveAll(s => s.Id == id) > 0;
            if (removed) SaveLocked();
        }
        if (removed) Changed?.Invoke();
        return removed;
    }

    private void SaveLocked()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path))!);
        var tmp = _path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(new SceneFile { Version = 1, Scenes = _scenes }, Json));
        AtomicFile.Replace(tmp, _path);
    }

    public static Scene Sanitize(Scene s)
    {
        ArgumentNullException.ThrowIfNull(s);
        var layers = (s.Layers ?? []).Take(Layouts.MaxLayers)
            .Select(l => l with { Source = l.Source.Clamp(), Dest = l.Dest.Clamp(), Adjust = (l.Adjust ?? ColorAdjust.None).Clamp(), Opacity = Math.Clamp(l.Opacity, 0f, 1f) })
            .ToList();
        return s with { Name = string.IsNullOrWhiteSpace(s.Name) ? s.Id : s.Name.Trim(), Layers = layers, Transition = (s.Transition ?? Transition.DefaultFade).Clamp() };
    }

    private sealed class SceneFile
    {
        public int Version { get; set; }
        public List<Scene>? Scenes { get; set; }
    }
}
