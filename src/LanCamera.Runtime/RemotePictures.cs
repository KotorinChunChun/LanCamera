using System.Buffers;
using LanCamera.Core;
using LanCamera.Remote;
using LanCamera.Runtime.Media;
using LanCamera.Runtime.Native;
using LanCamera.Runtime.Net;

namespace LanCamera.Runtime;

public static class PictureSize
{
    /// <summary>Largest even size within the limits that keeps the picture's shape (4:3 cameras stay 4:3).</summary>
    public static (int Width, int Height) Fit(int width, int height, int maxWidth, int maxHeight)
    {
        var scale = Math.Min(1.0, Math.Min((double)maxWidth / width, (double)maxHeight / height));
        return (Math.Clamp((int)Math.Round(width * scale / 2) * 2, 2, maxWidth), Math.Clamp((int)Math.Round(height * scale / 2) * 2, 2, maxHeight));
    }

    /// <summary>The same for the shown part of a picture.</summary>
    public static (int Width, int Height) Fit(int width, int height, RectF part, int maxWidth, int maxHeight) =>
        Fit(Math.Max(2, (int)Math.Round(width * part.W)), Math.Max(2, (int)Math.Round(height * part.H)), maxWidth, maxHeight);
}

/// <summary>JPEG pictures for controller pages. Each picture is encoded once, on demand, and shared by all viewers.</summary>
internal sealed class RemotePictures(LanCameraNode node, CompositionEngine composition) : IRemoteVideoSource
{
    private const int TileWidth = 320, TileHeight = 180, LargeWidth = 960, LargeHeight = 540; // turned for upright pictures
    private readonly object _watchGate = new();
    private readonly MonitorBuffer _program = new(node);
    private readonly MonitorBuffer _preview = new(node);
    private readonly object _encodeGate = new();
    private readonly Dictionary<(InputRef, bool), (RemotePicture Picture, RectF Part)> _inputs = [];
    private int _programWatchers, _previewWatchers, _inputWatchers;
    public IDisposable WatchPreview()
    {
        lock (_watchGate)
            if (_previewWatchers++ == 0) composition.WebPreviewMonitor += _preview.Copy;
        node.AddBrowserView();
        return new Lease(() =>
        {
            node.RemoveBrowserView();
            lock (_watchGate)
            {
                if (--_previewWatchers > 0) return;
                composition.WebPreviewMonitor -= _preview.Copy;
                _preview.Reset();
            }
        });
    }

    public IDisposable WatchProgram()
    {
        lock (_watchGate)
            if (_programWatchers++ == 0) composition.ProgramMonitor += _program.Copy;
        node.AddBrowserView();
        return new Lease(() =>
        {
            node.RemoveBrowserView();
            lock (_watchGate)
            {
                if (--_programWatchers > 0) return;
                composition.ProgramMonitor -= _program.Copy;
                _program.Reset();
            }
        });
    }

    public IDisposable WatchInputs(string? inputRef)
    {
        // An unknown name keeps nothing: the page may ask for a camera that has just gone.
        var viewing = inputRef is null ? node.BeginViewing() : InputRef.TryParse(inputRef, out var input) ? node.BeginViewing(input) : null;
        lock (_watchGate) _inputWatchers++;
        node.AddBrowserView();
        return new Lease(() =>
        {
            node.RemoveBrowserView();
            viewing?.Dispose();
            lock (_watchGate)
                if (--_inputWatchers == 0)
                    lock (_encodeGate) _inputs.Clear();
        });
    }

    private sealed class Lease(Action end) : IDisposable
    {
        private Action? _end = end;

        public void Dispose() => Interlocked.Exchange(ref _end, null)?.Invoke();
    }

    public RemotePicture? Program(long after) => _program.Read(after, 72);
    public RemotePicture? Preview(long after) => node.Switcher?.Instant == false ? _preview.Read(after, 60) : null;

    // The render thread copies only. Each monitor encodes at most once per frame across all viewers.
    private sealed class MonitorBuffer(LanCameraNode owner)
    {
        private readonly object _gate = new(), _encode = new();
        private MonitorImage? _latest;
        private RemotePicture? _cached;
        private long _version;

        public void Reset() { lock (_gate) _latest = null; }

        public void Copy(MonitorImage image)
        {
            lock (_gate)
            {
                if (owner.SendingStopped) { _latest = null; return; }
                var data = _latest?.Bgra;
                if (data?.Length != image.Bgra.Length) data = new byte[image.Bgra.Length];
                image.Bgra.CopyTo(data, 0);
                _latest = image with { Bgra = data };
                _version++;
            }
        }

        public RemotePicture? Read(long after, int quality)
        {
            lock (_encode)
            {
                MonitorImage image;
                byte[] copy;
                long version;
                lock (_gate)
                {
                    if (owner.SendingStopped || _latest is null || after == _version) return null;
                    if (_cached?.Version == _version) return _cached;
                    image = _latest;
                    version = _version;
                    copy = ArrayPool<byte>.Shared.Rent(image.Bgra.Length);
                    image.Bgra.CopyTo(copy, 0);
                }
                try
                {
                    var jpeg = Jpeg.FromBgra(copy, image.Width * 4, image.Width, image.Height, quality);
                    if (owner.SendingStopped) return null;
                    return _cached = new RemotePicture(version, jpeg, image.StateVersion);
                }
                finally { ArrayPool<byte>.Shared.Return(copy); }
            }
        }
    }

    public RemotePicture? Input(string inputRef, bool large, long after)
    {
        if (node.SendingStopped || !InputRef.TryParse(inputRef, out var input)) return null;
        using var frame = node.AcquireView(input, after, out var count);
        if (frame is null) return null;
        // A tile shows what is sent on; the large picture stays whole, the page cuts it out itself while it is being adjusted.
        var part = large ? RectF.Full : node.ShownPart(input);
        lock (_encodeGate)
        {
            if (node.SendingStopped) return null;
            if (_inputs.TryGetValue((input, large), out var cached) && cached.Picture.Version == count && cached.Part == part) return cached.Picture;
            RemotePicture picture;
            if (large)
            {
                var (w, h) = frame.Height > frame.Width ? PictureSize.Fit(frame.Width, frame.Height, LargeHeight, LargeWidth) : PictureSize.Fit(frame.Width, frame.Height, LargeWidth, LargeHeight);
                picture = new RemotePicture(count, frame.ToJpeg(w, h, 78));
            }
            else
            {
                var (w, h) = PictureSize.Fit(frame.Width, frame.Height, part, TileWidth, TileHeight);
                var buffer = ArrayPool<byte>.Shared.Rent(w * h * 4);
                try
                {
                    frame.CopyToBgra(part, buffer, w * 4, w, h);
                    picture = new RemotePicture(count, Jpeg.FromBgra(buffer, w * 4, w, h, 65));
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
            }
            if (node.SendingStopped) return null;
            _inputs[(input, large)] = (picture, part);
            return picture;
        }
    }
}
