using LanCamera.Core;
using LanCamera.Runtime.Media;
using LanCamera.Runtime.Native;

namespace LanCamera.Runtime.Net;

public sealed partial class LanCameraNode
{
    private ScreenInput? _screenInput;

    /// <summary>One picker session. The title and the handle of the window stay on the desktop.</summary>
    public ScreenInput BeginScreenInput()
    {
        if (IsDisplay || _stopping) throw new InvalidOperationException("この役割では画面を共有できません。");
        var input = new ScreenInput(this);
        if (Interlocked.CompareExchange(ref _screenInput, input, null) is not null)
        {
            input.Dispose();
            throw new InvalidOperationException("既に画面を共有しています。");
        }
        try { Sources.AddScreen(input.Source); }
        catch { input.Dispose(); throw; }
        return input;
    }

    internal void EndScreenInput(ScreenInput input)
    {
        if (Interlocked.CompareExchange(ref _screenInput, null, input) != input) return;
        var key = input.Source.Key;
        var id = LocalInput(key);
        Sources.RemoveScreen(input.Source);
        EndInput(key, "screen-ended");
        Switcher?.TakeOut(i => i == id);
        lock (_gate) _wanted.Remove(id);
        ApplySoon();
    }
}

/// <summary>Consumes only raw BGRA from the selected surface. Never relabel an existing camera or decoded frame.</summary>
public sealed class ScreenInput : IDisposable
{
    private readonly LanCameraNode _node;
    private readonly object _gate = new();
    private readonly IDisposable _lease;
    private readonly ulong _origin;
    private long _sequence;
    private bool _closed;

    internal ScreenInput(LanCameraNode node)
    {
        _node = node;
        var id = Guid.NewGuid();
        _origin = BitConverter.ToUInt64(id.ToByteArray());
        Source = new LocalSource(new LocalSourceDescriptor($"screen-{id:N}", InputOrigin.ScreenCapture,
            CameraKind.Unknown, "", false), "画面共有", null, _ => new ScreenLease());
        _lease = Source.Acquire(); // live until explicit stop, including when the main window is minimized
    }

    private sealed class ScreenLease : IDisposable { public void Dispose() { } }
    internal LocalSource Source { get; }
    public InputRef Input => _node.LocalInput(Source.Key);

    public void Push(ReadOnlySpan<byte> pixels, int stride, int width, int height)
    {
        if (width is < 2 or > 8192 || height is < 2 or > 8192 || stride < width * 4 || (long)stride * height > pixels.Length)
            throw new ArgumentException("画面のサイズが不正です。", nameof(pixels));
        long capture = MediaLibrary.Now100ns();
        using var frame = VideoFrame.FromBgra(pixels, stride, width & ~1, height & ~1);
        lock (_gate)
        {
            if (_closed) return;
            frame.SetMeta(capture, ++_sequence, _origin, Lcm.FlagScreenCapture);
            Source.OnFrame(frame);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_closed) return;
            _closed = true;
        }
        Source.OnStatus(LocalSourceStatus.Removed);
        _node.EndScreenInput(this);
        _lease.Dispose();
    }
}
