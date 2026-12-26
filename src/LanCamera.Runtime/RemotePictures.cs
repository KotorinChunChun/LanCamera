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
    private readonly object _programGate = new();
    private readonly object _encodeGate = new();
    private readonly Dictionary<(InputRef, bool), (RemotePicture Picture, RectF Part)> _inputs = [];
    private RemotePicture? _program;
    private byte[] _latest = [];
    private int _width, _height;
    private long _version;
    private int _programWatchers, _inputWatchers;
    private bool _stale; // the last picture is from before a pause

    public IDisposable WatchProgram()
    {
        lock (_watchGate)
            if (_programWatchers++ == 0) composition.ProgramMonitor += OnProgram;
        node.AddBrowserView();
        return new Lease(() =>
        {
            node.RemoveBrowserView();
            lock (_watchGate)
            {
                if (--_programWatchers > 0) return;
                composition.ProgramMonitor -= OnProgram;
                lock (_programGate) _stale = true;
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

    /// <summary>Render thread: copy only.</summary>
    private void OnProgram(MonitorImage image)
    {
        lock (_programGate)
        {
            if (node.SendingStopped) { _stale = true; return; }
            if (_latest.Length != image.Bgra.Length) _latest = new byte[image.Bgra.Length];
            Buffer.BlockCopy(image.Bgra, 0, _latest, 0, _latest.Length);
            (_width, _height) = (image.Width, image.Height);
            _version++;
            _stale = false;
        }
    }

    public RemotePicture? Program(long after)
    {
        lock (_encodeGate)
        {
            byte[] copy;
            long version;
            int w, h;
            lock (_programGate)
            {
                if (node.SendingStopped || _version == 0 || _stale || _version == after) return null;
                if (_program?.Version == _version) return _program;
                (copy, version, w, h) = (ArrayPool<byte>.Shared.Rent(_latest.Length), _version, _width, _height);
                Buffer.BlockCopy(_latest, 0, copy, 0, _latest.Length);
            }
            try
            {
                var picture = new RemotePicture(version, Jpeg.FromBgra(copy, w * 4, w, h, 72));
                if (node.SendingStopped) return null;
                return _program = picture;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(copy);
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
