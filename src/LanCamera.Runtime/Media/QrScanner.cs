using System.Diagnostics;
using LanCamera.Runtime.Native;
using ZXing;
using ZXing.Common;
using ZXing.QrCode;

namespace LanCamera.Runtime.Media;

/// <summary>Finds a QR code in a picture. Pictures stay in memory; nothing is stored, sent or logged.</summary>
public static class QrReader
{
    private static readonly Dictionary<DecodeHintType, object> Hints = new() { [DecodeHintType.TRY_HARDER] = true };

    public static string? Read(ReadOnlySpan<byte> bgra, int width, int height)
    {
        var grey = new byte[width * height];
        for (int i = 0, p = 0; i < grey.Length; i++, p += 4) grey[i] = (byte)((bgra[p] * 29 + bgra[p + 1] * 150 + bgra[p + 2] * 77) >> 8);
        var source = new RGBLuminanceSource(grey, width, height, RGBLuminanceSource.BitmapFormat.Gray8);
        // Local contrast suits uneven light, one threshold for the whole picture suits a blurred code.
        return new QRCodeReader().decode(new BinaryBitmap(new HybridBinarizer(source)), Hints)?.Text
            ?? new QRCodeReader().decode(new BinaryBitmap(new GlobalHistogramBinarizer(source)), Hints)?.Text;
    }
}

/// <summary>
/// Reads QR codes from one camera of this PC until disposed. The camera is shared: sending and 本番 go on undisturbed, and
/// it closes afterwards if nobody else uses it.
/// </summary>
public sealed class QrScanner : IDisposable
{
    private const int MaxWidth = 1280, MaxHeight = 720;
    private readonly IFrameFeed _feed;
    private readonly Func<IDisposable> _open;
    private readonly Thread _thread;
    private volatile bool _stop;

    public QrScanner(LocalSource camera) : this(camera, camera.Acquire) { }

    internal QrScanner(IFrameFeed feed, Func<IDisposable> open)
    {
        _feed = feed;
        _open = open;
        _thread = new Thread(Run) { IsBackground = true, Name = "qr-scan", Priority = ThreadPriority.BelowNormal };
    }

    /// <summary>A picture for the screen (BGRA, width, height). The buffer is used again: copy it. Raised on the reading thread.</summary>
    public event Action<byte[], int, int>? Picture;

    /// <summary>Text of a QR code, at most five times a second. Raised on the reading thread.</summary>
    public event Action<string>? Found;

    /// <summary>The camera could not be opened. Raised on the reading thread.</summary>
    public event Action? Failed;

    public void Start() => _thread.Start();

    private void Run()
    {
        try
        {
            using var lease = _open();
            var buffer = new byte[MaxWidth * MaxHeight * 4];
            long seen = 0;
            var lastRead = 0L;
            while (!_stop)
            {
                Thread.Sleep(50);
                var count = _feed.FrameCount;
                if (count == seen) continue;
                using var frame = _feed.AcquireLatest();
                if (frame is null) continue;
                seen = count;
                var (w, h) = PictureSize.Fit(frame.Width, frame.Height, MaxWidth, MaxHeight);
                frame.CopyToBgra(buffer.AsSpan(0, w * h * 4), w * 4, w, h);
                if (_stop) return;
                Picture?.Invoke(buffer, w, h);
                if (lastRead != 0 && Stopwatch.GetElapsedTime(lastRead) < TimeSpan.FromMilliseconds(200)) continue;
                lastRead = Stopwatch.GetTimestamp();
                if (QrReader.Read(buffer.AsSpan(0, w * h * 4), w, h) is { } text && !_stop) Found?.Invoke(text);
            }
        }
        catch (Exception ex) when (ex is NativeMediaException or ObjectDisposedException or InvalidOperationException)
        {
            RuntimeLog.Warn($"qr camera: {ex.GetType().Name}");
            if (!_stop) Failed?.Invoke();
        }
    }

    /// <summary>Does not wait: opening a camera can take a moment, and the camera is given back as soon as that ends.</summary>
    public void Dispose() => _stop = true;
}
