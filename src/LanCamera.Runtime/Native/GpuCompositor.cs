using LanCamera.Core;

namespace LanCamera.Runtime.Native;

/// <summary>A layer bound to a compositor input slot.</summary>
public readonly record struct SlotLayer(int Slot, Core.RectF Source, Core.RectF Dest, ColorAdjust Adjust, float Opacity, bool Border);

/// <summary>
/// Managed wrapper of the stateless native compositor: input slots are shared, scenes are passed per call,
/// so program and preview renders cannot influence each other.
/// </summary>
public sealed unsafe class GpuCompositor : IDisposable
{
    public const int MaxSlots = 32;
    private nint _native;

    public GpuCompositor(bool forceWarp = false)
    {
        MediaLibrary.EnsureInitialized();
        Lcm.Check(Lcm.lcm_compositor_create(forceWarp ? 1u : 0u, out _native), "lcm_compositor_create");
        Lcm.lcm_compositor_get_info(_native, out var info);
        Adapter = Lcm.FromFixed(info.Adapter, 128);
        IsHardware = info.IsHardware != 0;
    }

    public string Adapter { get; }
    public bool IsHardware { get; }

    public double LastRenderMs
    {
        get
        {
            Lcm.lcm_compositor_get_info(_native, out var info);
            return info.LastRenderMs;
        }
    }

    /// <summary>Sets (or clears with null) the image of a slot. Thread-safe with respect to render.</summary>
    public void SetInput(int slot, VideoFrame? frame)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(slot);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(slot, MaxSlots);
        Lcm.Check(Lcm.lcm_compositor_set_input(_native, slot, frame?.Handle ?? 0), "lcm_compositor_set_input");
    }

    public VideoFrame RenderNv12(IReadOnlyList<SlotLayer> a, IReadOnlyList<SlotLayer>? b, float mix, int width, int height)
    {
        var da = Build(a);
        nint f;
        if (b is null)
        {
            Lcm.Check(Lcm.lcm_compositor_render_nv12(_native, &da, null, 0, width, height, out f), "lcm_compositor_render_nv12");
        }
        else
        {
            var db = Build(b);
            Lcm.Check(Lcm.lcm_compositor_render_nv12(_native, &da, &db, Math.Clamp(mix, 0, 1), width, height, out f), "lcm_compositor_render_nv12");
        }
        return VideoFrame.FromOwned(f);
    }

    public void RenderBgra(IReadOnlyList<SlotLayer> a, IReadOnlyList<SlotLayer>? b, float mix, int width, int height, Span<byte> dst, int stride)
    {
        var da = Build(a);
        fixed (byte* p = dst)
        {
            if (b is null)
            {
                Lcm.Check(Lcm.lcm_compositor_render_bgra(_native, &da, null, 0, width, height, p, stride), "lcm_compositor_render_bgra");
            }
            else
            {
                var db = Build(b);
                Lcm.Check(Lcm.lcm_compositor_render_bgra(_native, &da, &db, Math.Clamp(mix, 0, 1), width, height, p, stride), "lcm_compositor_render_bgra");
            }
        }
    }

    private static Lcm.SceneDesc Build(IReadOnlyList<SlotLayer> layers)
    {
        var d = new Lcm.SceneDesc { BackgroundBgra = 0xFF000000 };
        var n = Math.Min(layers.Count, Lcm.MaxLayers);
        d.LayerCount = n;
        for (var i = 0; i < n; i++)
        {
            var l = layers[i];
            d.Layers[i] = new Lcm.Layer
            {
                InputSlot = l.Slot,
                Flags = l.Border ? 1u : 0u,
                Source = new Lcm.RectF(l.Source.X, l.Source.Y, l.Source.W, l.Source.H),
                Dest = new Lcm.RectF(l.Dest.X, l.Dest.Y, l.Dest.W, l.Dest.H),
                Opacity = l.Opacity,
                Adjust = new Lcm.ColorAdjust { Brightness = l.Adjust.Brightness, Contrast = l.Adjust.Contrast, Saturation = l.Adjust.Saturation, Hue = l.Adjust.Hue, Gamma = l.Adjust.Gamma },
            };
        }
        return d;
    }

    public void Dispose()
    {
        var n = Interlocked.Exchange(ref _native, 0);
        if (n != 0) Lcm.lcm_compositor_close(n);
    }
}
