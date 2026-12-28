using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using LanCamera.Core;

namespace LanCamera.Runtime.Native;

/// <summary>Process-wide init of the native media library.</summary>
public static class MediaLibrary
{
    private static readonly object Gate = new();
    private static bool _initialized;

    public static void EnsureInitialized()
    {
        lock (Gate)
        {
            if (_initialized) return;
            Lcm.Check(Lcm.lcm_initialize(Lcm.ApiVersion), "lcm_initialize");
            _initialized = true;
        }
    }

    public static long Now100ns() => Lcm.lcm_clock_now_100ns();
}

/// <summary>Owned reference to a native NV12 frame. Dispose releases the reference.</summary>
public sealed unsafe class VideoFrame : IDisposable
{
    private nint _handle;

    private VideoFrame(nint handle) { _handle = handle; }

    /// <summary>Wraps a borrowed frame (callback argument) by taking a new reference.</summary>
    internal static VideoFrame FromBorrowed(nint handle)
    {
        Lcm.lcm_frame_addref(handle);
        return new VideoFrame(handle);
    }

    internal static VideoFrame FromOwned(nint handle) => new(handle);

    public static VideoFrame FromBgra(ReadOnlySpan<byte> bgra, int stride, int width, int height)
    {
        fixed (byte* p = bgra)
        {
            Lcm.Check(Lcm.lcm_frame_from_bgra(p, stride, width, height, out var h), "lcm_frame_from_bgra");
            return new VideoFrame(h);
        }
    }

    internal nint Handle => _handle != 0 ? _handle : throw new ObjectDisposedException(nameof(VideoFrame));

    public VideoFrame AddRef()
    {
        Lcm.lcm_frame_addref(Handle);
        return new VideoFrame(_handle);
    }

    internal Lcm.FrameInfo Info
    {
        get
        {
            Lcm.lcm_frame_get_info(Handle, out var i);
            return i;
        }
    }

    public int Width => Info.Width;
    public int Height => Info.Height;
    public long Capture100ns => Info.Capture100ns;
    public long Sequence => Info.Sequence;
    public uint Flags => Info.Flags;
    public bool IsDerived => (Info.Flags & (Lcm.FlagDecoded | Lcm.FlagComposited)) != 0;
    public bool IsComposited => (Info.Flags & Lcm.FlagComposited) != 0;
    public bool IsPlaceholder => (Info.Flags & Lcm.FlagPlaceholder) != 0;

    /// <summary>Allow-list for sending: a local camera or test generator frame, never derived or placeholder.</summary>
    public bool IsSendableOrigin => (Info.Flags & (Lcm.FlagPhysicalCapture | Lcm.FlagTestPattern)) != 0 && !IsDerived && !IsPlaceholder;

    internal bool IsScreenFrame => Flags == Lcm.FlagScreenCapture;

    public void SetMeta(long capture100ns, long sequence, ulong origin, uint flags)
        => Lcm.Check(Lcm.lcm_frame_set_meta(Handle, capture100ns, sequence, origin, flags), "lcm_frame_set_meta");

    public void CopyToBgra(Span<byte> dst, int dstStride, int dstWidth, int dstHeight)
    {
        fixed (byte* p = dst)
            Lcm.Check(Lcm.lcm_frame_to_bgra(Handle, p, dstStride, dstWidth, dstHeight), "lcm_frame_to_bgra");
    }

    /// <summary>Only the part <paramref name="region"/> of the picture.</summary>
    public void CopyToBgra(Core.RectF region, Span<byte> dst, int dstStride, int dstWidth, int dstHeight)
    {
        var r = new Lcm.RectF(region.X, region.Y, region.W, region.H);
        fixed (byte* p = dst)
            Lcm.Check(Lcm.lcm_frame_region_to_bgra(Handle, &r, p, dstStride, dstWidth, dstHeight), "lcm_frame_region_to_bgra");
    }

    /// <summary>Decodes a JPEG received from a browser; the frame is marked as received video (never sendable).</summary>
    public static VideoFrame FromJpeg(ReadOnlySpan<byte> data)
    {
        fixed (byte* p = data)
        {
            Lcm.Check(Lcm.lcm_frame_from_jpeg(p, data.Length, out var h), "lcm_frame_from_jpeg");
            return new VideoFrame(h);
        }
    }

    /// <summary>Scaled JPEG of this frame for the browser page.</summary>
    public byte[] ToJpeg(int width, int height, int quality) => Jpeg.Encode(width, height, (dst, capacity) =>
    {
        Lcm.Check(Lcm.lcm_jpeg_from_frame(Handle, width, height, quality, (byte*)dst, capacity, out var size), "lcm_jpeg_from_frame");
        return size;
    });

    public MeterReading ReadMeter(Core.RectF? region = null)
    {
        Lcm.MeterResult r;
        if (region is { } g)
        {
            var rr = new Lcm.RectF(g.X, g.Y, g.W, g.H);
            Lcm.lcm_meter_read(Handle, &rr, out r);
        }
        else
        {
            Lcm.lcm_meter_read(Handle, null, out r);
        }
        return new MeterReading(r.Valid != 0, r.SourceTag, r.Sequence, r.Capture100ns);
    }

    public void Dispose()
    {
        var h = Interlocked.Exchange(ref _handle, 0);
        if (h != 0) Lcm.lcm_frame_release(h);
    }
}

internal static unsafe class Jpeg
{
    public static byte[] Encode(int width, int height, Func<nint, int, int> encode)
    {
        // Noise at high quality stays below two bytes per pixel in 4:2:0; the native side fails rather than overruns.
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(width * height * 2 + 4096);
        try
        {
            fixed (byte* p = buffer) return buffer.AsSpan(0, encode((nint)p, buffer.Length)).ToArray();
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public static byte[] FromBgra(ReadOnlySpan<byte> bgra, int stride, int width, int height, int quality)
    {
        fixed (byte* p = bgra)
        {
            var src = (nint)p;
            return Encode(width, height, (dst, capacity) =>
            {
                Lcm.Check(Lcm.lcm_jpeg_from_bgra((byte*)src, stride, width, height, quality, (byte*)dst, capacity, out var size), "lcm_jpeg_from_bgra");
                return size;
            });
        }
    }
}

public readonly record struct MeterReading(bool Valid, uint SourceTag, long Sequence, long Capture100ns);

public sealed record CaptureDevice(string Id, string Name, string HardwareKey, CameraKind Kind);

public sealed record CaptureFormat(int Index, string Subtype, int Width, int Height, int FpsNum, int FpsDen)
{
    public double Fps => FpsDen == 0 ? 0 : (double)FpsNum / FpsDen;
    public override string ToString() => $"{Subtype} {Width}x{Height}@{Fps:0.##}";
}

public static unsafe class CaptureDevices
{
    public static IReadOnlyList<CaptureDevice> Enumerate()
    {
        MediaLibrary.EnsureInitialized();
        var buf = new Lcm.DeviceInfo[32];
        int count;
        fixed (Lcm.DeviceInfo* p = buf) Lcm.Check(Lcm.lcm_device_enumerate(p, buf.Length, out count), "lcm_device_enumerate");
        var list = new List<CaptureDevice>();
        for (var i = 0; i < Math.Min(count, buf.Length); i++)
        {
            fixed (Lcm.DeviceInfo* d = &buf[i])
                list.Add(new CaptureDevice(Lcm.FromFixed(d->Id, 512), Lcm.FromFixed(d->Name, 256), Lcm.FromFixed(d->HardwareKey, 256), (CameraKind)d->Kind));
        }
        return list;
    }

    public static IReadOnlyList<CaptureFormat> Formats(string deviceId)
    {
        MediaLibrary.EnsureInitialized();
        var buf = new Lcm.Format[512];
        int count;
        fixed (Lcm.Format* p = buf) Lcm.Check(Lcm.lcm_device_formats(deviceId, p, buf.Length, out count), "lcm_device_formats");
        return buf.Take(Math.Min(count, buf.Length)).Select(f => new CaptureFormat(f.Index, Lcm.FourCC(f.Subtype), f.Width, f.Height, f.FpsNum, f.FpsDen)).ToList();
    }
}

public enum CaptureState
{
    Starting = 0,
    Running = 1,
    InUse = 2,
    AccessDenied = 3,
    Removed = 4,
    Failed = 5,
    Stopped = 6,
}

/// <summary>
/// Capture statistics. Width/Height are what actually arrives (after decode); ChosenWidth/ChosenHeight are what was
/// requested from the device. Candidates is a compact list of the offered sizes with their best rate, Reason the
/// native decision (<see cref="CaptureFormatReason"/>) and ReasonText the Japanese display text.
/// </summary>
public sealed record CaptureStatistics(CaptureState State, string Subtype, int Width, int Height, double NominalFps, double MeasuredFps, long Delivered, long Dropped, bool HwDecode, int Restarts,
    int ChosenWidth = 0, int ChosenHeight = 0, int CandidateCount = 0, string Candidates = "", string Reason = "", string ReasonText = "");

/// <summary>Mirrors LCM_FORMAT_REASON_*. The decision itself is made only in native code (ChooseFormat in cap_device_classify.h).</summary>
public enum CaptureFormatReason
{
    None = 0,
    Explicit = 1,
    Uhd = 2,
    FhdNoUhd = 3,
    FhdUhdLowRate = 4,
    Fallback = 5,
}

/// <summary>Display text for the native format choice (pure; no device access).</summary>
public static class CaptureFormatText
{
    public static string Fps(double fps) => Math.Round(fps, 2).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);

    public static string Size(int w, int h) => w == 3840 && h == 2160 ? "4K" : w == 1920 && h == 1080 ? "1080p" : $"{w}×{h}";

    /// <summary>
    /// Japanese reason, e.g. 「4K は 15fps のみのため 1080p30 で取得」. When the delivered size is smaller than the requested
    /// one the text says so: an upscaled lower resolution is never reported as 4K input.
    /// </summary>
    public static string Reason(CaptureFormatReason reason, int chosenW, int chosenH, double chosenFps, double uhdBestFps, int deliveredW = 0, int deliveredH = 0)
    {
        var chosen = $"{Size(chosenW, chosenH)} {Fps(chosenFps)}fps";
        var text = reason switch
        {
            CaptureFormatReason.Uhd => $"4K を優先して {chosen} で取得",
            CaptureFormatReason.FhdNoUhd => $"4K 非対応のため {chosen} で取得",
            CaptureFormatReason.FhdUhdLowRate => $"4K は {Fps(uhdBestFps)}fps のみのため {chosen} で取得",
            CaptureFormatReason.Fallback when uhdBestFps > 0 => $"4K は {Fps(uhdBestFps)}fps のみのため {chosen} で取得",
            CaptureFormatReason.Fallback => $"4K・1080p30 非対応のため {chosen} で取得",
            CaptureFormatReason.Explicit => $"指定形式 {chosen} で取得",
            _ => "取得できる形式がありません",
        };
        if (reason != CaptureFormatReason.None && deliveredW > 0 && deliveredH > 0 && (deliveredW < chosenW || deliveredH < chosenH))
            text += $"（実際の入力は {deliveredW}×{deliveredH}）";
        return text;
    }

    /// <summary>Offered sizes, largest first, each with its best rate: "3840×2160@15, 1920×1080@30, 640×480@30".</summary>
    public static string Summary(IEnumerable<CaptureFormat> formats, int maxSizes = 6)
    {
        var sizes = formats.Where(f => f.Width > 0 && f.Height > 0 && f.Fps > 0)
            .GroupBy(f => (f.Width, f.Height))
            .Select(g => (g.Key.Width, g.Key.Height, Fps: g.Max(f => f.Fps)))
            .OrderByDescending(x => (long)x.Width * x.Height).ThenByDescending(x => x.Fps)
            .ToList();
        var shown = string.Join(", ", sizes.Take(maxSizes).Select(x => $"{x.Width}×{x.Height}@{Fps(x.Fps)}"));
        return sizes.Count > maxSizes ? $"{shown} ほか{sizes.Count - maxSizes}種" : shown;
    }
}

/// <summary>Base for native objects that call back into managed code through a GCHandle.</summary>
public abstract class NativeCallbackObject : IDisposable
{
    private GCHandle _self;
    protected nint Native;
    private int _disposed;

    protected NativeCallbackObject()
    {
        _self = GCHandle.Alloc(this);
    }

    protected nint UserPointer => GCHandle.ToIntPtr(_self);

    protected static T? Target<T>(nint user) where T : class
    {
        if (user == 0) return null;
        return GCHandle.FromIntPtr(user).Target as T;
    }

    protected bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    protected abstract void CloseNative(nint native);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        var n = Interlocked.Exchange(ref Native, 0);
        if (n != 0) CloseNative(n); // synchronous: no callbacks after this returns
        if (_self.IsAllocated) _self.Free();
        GC.SuppressFinalize(this);
    }
}

/// <summary>A physical camera capture. Frames are NV12 with the physical-capture flag.</summary>
public sealed unsafe class CameraCapture : NativeCallbackObject
{
    public CameraCapture(string deviceId, int formatIndex, ulong originId)
    {
        MediaLibrary.EnsureInitialized();
        DeviceId = deviceId;
        var cfg = new Lcm.CaptureConfig { FormatIndex = formatIndex, OriginId = originId };
        Lcm.Check(Lcm.lcm_capture_open(deviceId, cfg, &OnFrameThunk, &OnStatusThunk, UserPointer, out Native), "lcm_capture_open");
    }

    public string DeviceId { get; }
    public event Action<VideoFrame>? FrameArrived;
    public event Action<CaptureState, int>? StateChanged;
    public CaptureState State { get; private set; }

    public CaptureStatistics Stats()
    {
        if (Native == 0) return new(CaptureState.Stopped, "", 0, 0, 0, 0, 0, 0, false, 0);
        Lcm.lcm_capture_get_stats(Native, out var s);
        var nominal = s.FpsDen == 0 ? 0 : (double)s.FpsNum / s.FpsDen;
        var reason = (CaptureFormatReason)s.FormatReason;
        return new((CaptureState)s.State, Lcm.FourCC(s.NativeSubtype), s.Width, s.Height, nominal, s.MeasuredFps, s.FramesDelivered, s.FramesDropped, s.HwDecode != 0, s.Restarts,
            s.ChosenWidth, s.ChosenHeight, s.FormatCount, CaptureFormatText.Summary(Formats()), reason.ToString(),
            s.FormatCount == 0 && reason == CaptureFormatReason.None ? "" : CaptureFormatText.Reason(reason, s.ChosenWidth, s.ChosenHeight, nominal, s.UhdBestFps, s.Width, s.Height));
    }

    /// <summary>Candidate formats the device offered in the current (or last) session.</summary>
    public IReadOnlyList<CaptureFormat> Formats()
    {
        if (Native == 0) return [];
        var buf = new Lcm.Format[512];
        int count;
        fixed (Lcm.Format* p = buf)
            if (Lcm.lcm_capture_get_formats(Native, p, buf.Length, out count) < 0) return [];
        return buf.Take(Math.Min(count, buf.Length)).Select(f => new CaptureFormat(f.Index, Lcm.FourCC(f.Subtype), f.Width, f.Height, f.FpsNum, f.FpsDen)).ToList();
    }

    internal int Move(int axis, int step) => Lcm.lcm_capture_move(Native, axis, step);
    protected override void CloseNative(nint native) => Lcm.lcm_capture_close(native);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnFrameThunk(nint user, nint frame)
    {
        var self = Target<CameraCapture>(user);
        if (self is null || self.IsDisposed) return;
        using var f = VideoFrame.FromBorrowed(frame);
        try { self.FrameArrived?.Invoke(f); } catch (Exception ex) { RuntimeLog.Error("capture frame handler", ex); }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnStatusThunk(nint user, int state, int hr)
    {
        var self = Target<CameraCapture>(user);
        if (self is null || self.IsDisposed) return;
        self.State = (CaptureState)state;
        try { self.StateChanged?.Invoke((CaptureState)state, hr); } catch (Exception ex) { RuntimeLog.Error("capture status handler", ex); }
    }
}

/// <summary>Synthetic test pattern with measurement barcode (test profiles only).</summary>
public sealed unsafe class TestPatternGenerator : NativeCallbackObject
{
    public TestPatternGenerator(int width, int height, int fps, ushort sourceTag, ulong originId, string label, bool startThread = true)
    {
        MediaLibrary.EnsureInitialized();
        var cfg = new Lcm.TestSrcConfig { Width = width, Height = height, FpsNum = fps, FpsDen = 1, SourceTag = sourceTag, OriginId = originId };
        Lcm.ToFixed(label, cfg.Label, 64);
        Lcm.Check(Lcm.lcm_testsrc_create(cfg, &OnFrameThunk, UserPointer, out Native), "lcm_testsrc_create");
        Width = width;
        Height = height;
        if (startThread) Lcm.Check(Lcm.lcm_testsrc_start(Native), "lcm_testsrc_start");
    }

    public int Width { get; }
    public int Height { get; }
    public event Action<VideoFrame>? FrameArrived;

    public VideoFrame Render(long sequence)
    {
        Lcm.Check(Lcm.lcm_testsrc_render(Native, sequence, out var f), "lcm_testsrc_render");
        return VideoFrame.FromOwned(f);
    }

    public void Start() => Lcm.Check(Lcm.lcm_testsrc_start(Native), "lcm_testsrc_start");

    public void Stop()
    {
        if (Native != 0) _ = Lcm.lcm_testsrc_stop(Native);
    }

    protected override void CloseNative(nint native) => Lcm.lcm_testsrc_close(native);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnFrameThunk(nint user, nint frame)
    {
        var self = Target<TestPatternGenerator>(user);
        if (self is null || self.IsDisposed) return;
        using var f = VideoFrame.FromBorrowed(frame);
        try { self.FrameArrived?.Invoke(f); } catch (Exception ex) { RuntimeLog.Error("testsrc frame handler", ex); }
    }
}

public sealed unsafe class FrameScaler : IDisposable
{
    private nint _native;

    public FrameScaler(bool forceCpu = false)
    {
        MediaLibrary.EnsureInitialized();
        Lcm.Check(Lcm.lcm_scaler_create(forceCpu ? 1u : 0u, out _native), "lcm_scaler_create");
    }

    public bool IsGpu => _native != 0 && Lcm.lcm_scaler_is_gpu(_native) != 0;

    public VideoFrame Scale(VideoFrame src, int width, int height, Core.RectF? crop = null)
    {
        nint f;
        if (crop is { } c)
        {
            var r = new Lcm.RectF(c.X, c.Y, c.W, c.H);
            Lcm.Check(Lcm.lcm_scaler_process(_native, src.Handle, &r, width, height, out f), "lcm_scaler_process");
        }
        else
        {
            Lcm.Check(Lcm.lcm_scaler_process(_native, src.Handle, null, width, height, out f), "lcm_scaler_process");
        }
        return VideoFrame.FromOwned(f);
    }

    public void Dispose()
    {
        var n = Interlocked.Exchange(ref _native, 0);
        if (n != 0) Lcm.lcm_scaler_close(n);
    }
}

public sealed record EncodedPacket(byte[] Data, long Capture100ns, long Sequence, bool Keyframe);

public sealed record CodecDescription(string Name, bool IsHardware);

/// <summary>H.264 encoder. Refuses received/composited frames (native defence in depth), except the one for the program of a receiver.</summary>
public sealed unsafe class H264Encoder : NativeCallbackObject
{
    public H264Encoder(int width, int height, int fps, int bitrateKbps, int gopFrames, bool preferHardware = true, bool forceSoftware = false, bool program = false)
    {
        MediaLibrary.EnsureInitialized();
        var flags = (forceSoftware ? Lcm.EncForceSw : (preferHardware ? Lcm.EncPreferHw : 0)) | (program ? Lcm.EncAllowDerived : 0);
        var cfg = new Lcm.EncoderConfig { Width = width, Height = height, FpsNum = fps, FpsDen = 1, BitrateKbps = bitrateKbps, GopFrames = gopFrames, Flags = flags };
        Lcm.Check(Lcm.lcm_encoder_create(cfg, &OnPacketThunk, UserPointer, out Native), "lcm_encoder_create");
        Width = width;
        Height = height;
        Lcm.lcm_encoder_get_info(Native, out var info);
        Description = new CodecDescription(Lcm.FromFixed(info.Name, 128), info.IsHardware != 0);
    }

    public int Width { get; }
    public int Height { get; }
    public CodecDescription Description { get; }
    public event Action<EncodedPacket>? PacketReady;

    /// <summary>Returns false when the encoder refused the frame (derived frame) instead of throwing.</summary>
    public bool Encode(VideoFrame frame, bool forceKeyframe)
    {
        ArgumentNullException.ThrowIfNull(frame);
        var hr = Lcm.lcm_encoder_encode(Native, frame.Handle, forceKeyframe ? 1 : 0);
        if (hr == unchecked((int)0x80070005)) return false; // E_ACCESSDENIED
        Lcm.Check(hr, "lcm_encoder_encode");
        return true;
    }

    public void SetBitrate(int kbps) => Lcm.Check(Lcm.lcm_encoder_set_bitrate(Native, kbps), "lcm_encoder_set_bitrate");

    protected override void CloseNative(nint native) => Lcm.lcm_encoder_close(native);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnPacketThunk(nint user, byte* data, int size, long capture, long seq, uint flags)
    {
        var self = Target<H264Encoder>(user);
        if (self is null || self.IsDisposed || size <= 0) return;
        var bytes = new ReadOnlySpan<byte>(data, size).ToArray();
        try { self.PacketReady?.Invoke(new EncodedPacket(bytes, capture, seq, (flags & Lcm.PacketKeyframe) != 0)); }
        catch (Exception ex) { RuntimeLog.Error("encoder packet handler", ex); }
    }
}

public sealed unsafe class H264Decoder : NativeCallbackObject
{
    public H264Decoder(ulong originId, bool preferHardware = true, bool forceSoftware = false)
    {
        MediaLibrary.EnsureInitialized();
        var flags = forceSoftware ? Lcm.DecForceSw : (preferHardware ? Lcm.DecPreferHw : 0);
        Lcm.Check(Lcm.lcm_decoder_create(flags, originId, &OnFrameThunk, UserPointer, out Native), "lcm_decoder_create");
        Lcm.lcm_decoder_get_info(Native, out var info);
        Description = new CodecDescription(Lcm.FromFixed(info.Name, 128), info.IsHardware != 0);
    }

    public CodecDescription Description { get; }
    public event Action<VideoFrame>? FrameDecoded;
    public bool NeedsKeyframe => Native != 0 && Lcm.lcm_decoder_needs_keyframe(Native) != 0;

    /// <summary>Returns false when the decoder dropped the input and needs a keyframe.</summary>
    public bool Decode(ReadOnlySpan<byte> accessUnit, long capture100ns, long sequence)
    {
        fixed (byte* p = accessUnit)
        {
            var hr = Lcm.lcm_decoder_decode(Native, p, accessUnit.Length, capture100ns, sequence);
            if (hr < 0) return false;
            return hr == Lcm.SOk;
        }
    }

    protected override void CloseNative(nint native) => Lcm.lcm_decoder_close(native);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnFrameThunk(nint user, nint frame)
    {
        var self = Target<H264Decoder>(user);
        if (self is null || self.IsDisposed) return;
        using var f = VideoFrame.FromBorrowed(frame);
        try { self.FrameDecoded?.Invoke(f); } catch (Exception ex) { RuntimeLog.Error("decoder frame handler", ex); }
    }
}

public sealed unsafe class VirtualCameraWriter : IDisposable
{
    private nint _native;

    public VirtualCameraWriter(string channel)
    {
        MediaLibrary.EnsureInitialized();
        Channel = channel;
        Lcm.Check(Lcm.lcm_vcam_writer_create(channel, out _native), "lcm_vcam_writer_create");
    }

    public string Channel { get; }

    /// <summary>True when written; false when no consumer channel exists.</summary>
    public bool Write(VideoFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        var hr = Lcm.lcm_vcam_writer_write(_native, frame.Handle);
        Lcm.Check(hr, "lcm_vcam_writer_write");
        return hr == Lcm.SOk;
    }

    /// <summary>Another live process owns this output channel; nothing is written until it stops (review R3).</summary>
    public bool OwnerBusy => _native != 0 && Lcm.lcm_vcam_writer_owner_busy(_native) != 0;

    public (int Width, int Height, bool Active, bool Open) Request()
    {
        var hr = Lcm.lcm_vcam_writer_get_request(_native, out var w, out var h, out var a);
        return (w, h, a != 0, hr == Lcm.SOk);
    }

    public void Dispose()
    {
        var n = Interlocked.Exchange(ref _native, 0);
        if (n != 0) Lcm.lcm_vcam_writer_close(n);
    }
}

/// <summary>Test inspector: consumer of a virtual-camera channel in the Local\ namespace.</summary>
public sealed unsafe class VirtualCameraInspector : IDisposable
{
    private nint _native;

    public VirtualCameraInspector(string channel, int width, int height)
    {
        MediaLibrary.EnsureInitialized();
        Lcm.Check(Lcm.lcm_vcam_reader_create(channel, width, height, out _native), "lcm_vcam_reader_create");
    }

    /// <summary>Shared-memory publication sequence, independent of the original source frame number.</summary>
    public long OutputSequence => Lcm.lcm_vcam_reader_sequence(_native);

    public VideoFrame? Read(int staleAfterMs, out bool producerAlive)
    {
        var hr = Lcm.lcm_vcam_reader_read(_native, staleAfterMs, out var alive, out var f);
        producerAlive = alive != 0;
        Lcm.Check(hr, "lcm_vcam_reader_read");
        return hr == Lcm.SOk ? VideoFrame.FromOwned(f) : null;
    }

    public void Dispose()
    {
        var n = Interlocked.Exchange(ref _native, 0);
        if (n != 0) Lcm.lcm_vcam_reader_close(n);
    }
}

/// <summary>Session/system registration of the Frame Server virtual camera.</summary>
public sealed class VirtualCameraRegistration : IDisposable
{
    private nint _native;

    private VirtualCameraRegistration(nint native) { _native = native; }

    public static bool SourceRegistered
    {
        get
        {
            MediaLibrary.EnsureInitialized();
            return Lcm.lcm_virtual_camera_source_registered() != 0;
        }
    }

    public static VirtualCameraRegistration Create(string friendlyName, bool systemLifetime)
    {
        MediaLibrary.EnsureInitialized();
        Lcm.Check(Lcm.lcm_virtual_camera_create(friendlyName, systemLifetime ? 1 : 0, 0, out var n), "lcm_virtual_camera_create");
        return new VirtualCameraRegistration(n);
    }

    public void Dispose()
    {
        var n = Interlocked.Exchange(ref _native, 0);
        if (n != 0) Lcm.lcm_virtual_camera_close(n);
    }
}
