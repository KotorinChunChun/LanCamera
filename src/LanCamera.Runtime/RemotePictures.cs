using System.Buffers;
using LanCamera.Core;
using LanCamera.Remote;
using LanCamera.Runtime.Media;
using LanCamera.Runtime.Native;
using LanCamera.Runtime.Net;

namespace LanCamera.Runtime;

/// <summary>JPEG pictures for controller pages. Each picture is encoded once, on demand, and shared by all viewers.</summary>
internal sealed class RemotePictures(LanCameraNode node, CompositionEngine composition) : IRemoteVideoSource
{
    private const int TileWidth = 320, TileHeight = 180, LargeWidth = 960, LargeHeight = 540;
    private readonly object _watchGate = new();
    private readonly object _programGate = new();
    private readonly object _encodeGate = new();
    private readonly Dictionary<(InputRef, bool), RemotePicture> _inputs = [];
    private RemotePicture? _program;
    private byte[] _latest = [];
    private int _width, _height;
    private long _version;
    private int _watchers;
    private IDisposable? _viewing;

    public IDisposable Watch()
    {
        lock (_watchGate)
        {
            if (_watchers++ == 0)
            {
                _viewing = node.BeginViewing();
                composition.ProgramMonitor += OnProgram;
            }
        }
        return new Lease(this);
    }

    private void Unwatch()
    {
        lock (_watchGate)
        {
            if (--_watchers > 0) return;
            _viewing?.Dispose();
            _viewing = null;
            composition.ProgramMonitor -= OnProgram;
            lock (_encodeGate) _inputs.Clear();
        }
    }

    private sealed class Lease(RemotePictures owner) : IDisposable
    {
        private int _done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0) owner.Unwatch();
        }
    }

    /// <summary>Render thread: copy only.</summary>
    private void OnProgram(MonitorImage image)
    {
        lock (_programGate)
        {
            if (_latest.Length != image.Bgra.Length) _latest = new byte[image.Bgra.Length];
            Buffer.BlockCopy(image.Bgra, 0, _latest, 0, _latest.Length);
            (_width, _height) = (image.Width, image.Height);
            _version++;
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
                if (_version == 0 || _version == after) return null;
                if (_program?.Version == _version) return _program;
                (copy, version, w, h) = (ArrayPool<byte>.Shared.Rent(_latest.Length), _version, _width, _height);
                Buffer.BlockCopy(_latest, 0, copy, 0, _latest.Length);
            }
            try
            {
                return _program = new RemotePicture(version, Jpeg.FromBgra(copy, w * 4, w, h, 72));
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(copy);
            }
        }
    }

    public RemotePicture? Input(string inputRef, bool large, long after)
    {
        if (!InputRef.TryParse(inputRef, out var input)) return null;
        using var frame = node.AcquireView(input, after, out var count);
        if (frame is null) return null;
        lock (_encodeGate)
        {
            if (_inputs.TryGetValue((input, large), out var cached) && cached.Version == count) return cached;
            var picture = new RemotePicture(count, large ? frame.ToJpeg(LargeWidth, LargeHeight, 78) : frame.ToJpeg(TileWidth, TileHeight, 65));
            _inputs[(input, large)] = picture;
            return picture;
        }
    }
}
