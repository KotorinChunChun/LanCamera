using System.Runtime.InteropServices;

namespace LanCamera.Runtime.Native;

// P/Invoke surface of LanCamera.Media.dll. Mirrors src/native/include/lancamera_media.h exactly.
#pragma warning disable CA1401, CA5392, SYSLIB1054
internal static unsafe partial class Lcm
{
    private const string Dll = "LanCamera.Media.dll";
    public const int ApiVersion = 1;
    public const int SOk = 0;
    public const int SFalse = 1;

    public const uint FlagPhysicalCapture = 0x0001;
    public const uint FlagTestPattern = 0x0002;
    public const uint FlagScreenCapture = 0x0004;
    public const uint FlagDecoded = 0x0010;
    public const uint FlagComposited = 0x0020;
    public const uint FlagPlaceholder = 0x0040;
    public const uint FlagUpscaledSource = 0x0100;

    public const uint EncPreferHw = 0x1, EncRequireHw = 0x2, EncForceSw = 0x4, EncAllowDerived = 0x100;
    public const uint DecPreferHw = 0x1, DecForceSw = 0x4;
    public const uint PacketKeyframe = 0x1;
    public const int MaxLayers = 17; // 16 cameras and the QR code

    [StructLayout(LayoutKind.Sequential)]
    public struct FrameInfo
    {
        public int Width, Height, Stride;
        public uint FourCC;
        public byte* Y;
        public byte* UV;
        public long Capture100ns;
        public long Sequence;
        public ulong OriginId;
        public uint Flags;
        public int Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct RectF
    {
        public float X, Y, W, H;
        public RectF(float x, float y, float w, float h) { X = x; Y = y; W = w; H = h; }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct DeviceInfo
    {
        public fixed char Id[512];
        public fixed char Name[256];
        public fixed char HardwareKey[256];
        public int Kind;
        public int Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Format
    {
        public int Index;
        public uint Subtype;
        public int Width, Height, FpsNum, FpsDen;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct CaptureConfig
    {
        public int FormatIndex;
        public int Reserved0;
        public ulong OriginId;
        public uint Flags;
        public int Reserved1;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct CaptureStats
    {
        public int State;
        public uint NativeSubtype;
        public int Width, Height, FpsNum, FpsDen;
        public double MeasuredFps;
        public long FramesDelivered, FramesDropped;
        public int HwDecode, Restarts;
        public int ChosenWidth, ChosenHeight, FormatCount, FormatReason;
        public double UhdBestFps, FhdBestFps;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct TestSrcConfig
    {
        public int Width, Height, FpsNum, FpsDen;
        public uint SourceTag, Flags;
        public ulong OriginId;
        public fixed char Label[64];
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MeterResult
    {
        public int Valid;
        public uint SourceTag;
        public long Sequence;
        public long Capture100ns;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct EncoderConfig
    {
        public int Width, Height, FpsNum, FpsDen, BitrateKbps, GopFrames;
        public uint Flags;
        public int Reserved;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct CodecInfo
    {
        public int IsHardware, Reserved;
        public fixed char Name[128];
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ColorAdjust
    {
        public float Brightness, Contrast, Saturation, Hue, Gamma, R0, R1, R2;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Layer
    {
        public int InputSlot;
        public uint Flags;
        public RectF Source;
        public RectF Dest;
        public float Opacity;
        public float Reserved;
        public ColorAdjust Adjust;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct SceneDesc
    {
        public int LayerCount;
        public uint BackgroundBgra;
        public LayerArray Layers;
    }

    [System.Runtime.CompilerServices.InlineArray(MaxLayers)]
    public struct LayerArray
    {
        private Layer _e0;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct CompositorInfo
    {
        public int IsHardware, Reserved;
        public fixed char Adapter[128];
        public double LastRenderMs;
    }

    // --- library
    [LibraryImport(Dll)] public static partial int lcm_initialize(int apiVersion);
    [LibraryImport(Dll)] public static partial void lcm_shutdown();
    [LibraryImport(Dll)] public static partial long lcm_clock_now_100ns();
    [LibraryImport(Dll)] public static partial void lcm_last_error_message(char* buffer, int capacity);

    // --- frames
    [LibraryImport(Dll)] public static partial int lcm_frame_alloc(int w, int h, out nint frame);
    [LibraryImport(Dll)] public static partial void lcm_frame_addref(nint frame);
    [LibraryImport(Dll)] public static partial void lcm_frame_release(nint frame);
    [LibraryImport(Dll)] public static partial int lcm_frame_get_info(nint frame, out FrameInfo info);
    [LibraryImport(Dll)] public static partial int lcm_frame_set_meta(nint frame, long capture100ns, long sequence, ulong origin, uint flags);
    [LibraryImport(Dll)] public static partial int lcm_frame_from_bgra(byte* bgra, int stride, int w, int h, out nint frame);
    [LibraryImport(Dll)] public static partial int lcm_frame_to_bgra(nint frame, byte* dst, int dstStride, int dstW, int dstH);
    [LibraryImport(Dll)] public static partial int lcm_frame_region_to_bgra(nint frame, RectF* region, byte* dst, int dstStride, int dstW, int dstH);
    [LibraryImport(Dll)] public static partial int lcm_jpeg_from_bgra(byte* bgra, int stride, int w, int h, int quality, byte* dst, int capacity, out int size);
    [LibraryImport(Dll)] public static partial int lcm_jpeg_from_frame(nint frame, int w, int h, int quality, byte* dst, int capacity, out int size);
    [LibraryImport(Dll)] public static partial int lcm_frame_from_jpeg(byte* data, int size, out nint frame);

    // --- scaler
    [LibraryImport(Dll)] public static partial int lcm_scaler_create(uint flags, out nint scaler);
    [LibraryImport(Dll)] public static partial int lcm_scaler_process(nint scaler, nint src, RectF* crop, int w, int h, out nint frame);
    [LibraryImport(Dll)] public static partial int lcm_scaler_is_gpu(nint scaler);
    [LibraryImport(Dll)] public static partial void lcm_scaler_close(nint scaler);

    // --- devices / capture
    [LibraryImport(Dll)] public static partial int lcm_device_enumerate(DeviceInfo* items, int capacity, out int count);
    [LibraryImport(Dll, StringMarshalling = StringMarshalling.Utf16)] public static partial int lcm_device_formats(string id, Format* items, int capacity, out int count);
    [LibraryImport(Dll, StringMarshalling = StringMarshalling.Utf16)]
    public static partial int lcm_capture_open(string id, in CaptureConfig config,
        delegate* unmanaged[Cdecl]<nint, nint, void> onFrame, delegate* unmanaged[Cdecl]<nint, int, int, void> onStatus, nint user, out nint capture);
    [LibraryImport(Dll)] public static partial int lcm_capture_get_stats(nint capture, out CaptureStats stats);
    [LibraryImport(Dll)] public static partial int lcm_capture_get_formats(nint capture, Format* items, int capacity, out int count);
    [LibraryImport(Dll)] public static partial int lcm_capture_move(nint capture, int axis, int step);
    [LibraryImport(Dll)] public static partial void lcm_capture_close(nint capture);

    // --- test source / meter
    [LibraryImport(Dll)] public static partial int lcm_testsrc_create(in TestSrcConfig config, delegate* unmanaged[Cdecl]<nint, nint, void> onFrame, nint user, out nint src);
    [LibraryImport(Dll)] public static partial int lcm_testsrc_start(nint src);
    [LibraryImport(Dll)] public static partial int lcm_testsrc_stop(nint src);
    [LibraryImport(Dll)] public static partial int lcm_testsrc_render(nint src, long sequence, out nint frame);
    [LibraryImport(Dll)] public static partial void lcm_testsrc_close(nint src);
    [LibraryImport(Dll)] public static partial int lcm_meter_read(nint frame, RectF* region, out MeterResult result);

    // --- encoder / decoder
    [LibraryImport(Dll)]
    public static partial int lcm_encoder_create(in EncoderConfig config, delegate* unmanaged[Cdecl]<nint, byte*, int, long, long, uint, void> onPacket, nint user, out nint encoder);
    [LibraryImport(Dll)] public static partial int lcm_encoder_encode(nint encoder, nint frame, int forceKeyframe);
    [LibraryImport(Dll)] public static partial int lcm_encoder_set_bitrate(nint encoder, int kbps);
    [LibraryImport(Dll)] public static partial int lcm_encoder_get_info(nint encoder, out CodecInfo info);
    [LibraryImport(Dll)] public static partial void lcm_encoder_close(nint encoder);
    [LibraryImport(Dll)] public static partial int lcm_decoder_create(uint flags, ulong origin, delegate* unmanaged[Cdecl]<nint, nint, void> onFrame, nint user, out nint decoder);
    [LibraryImport(Dll)] public static partial int lcm_decoder_decode(nint decoder, byte* data, int size, long capture100ns, long sequence);
    [LibraryImport(Dll)] public static partial int lcm_decoder_needs_keyframe(nint decoder);
    [LibraryImport(Dll)] public static partial int lcm_decoder_get_info(nint decoder, out CodecInfo info);
    [LibraryImport(Dll)] public static partial void lcm_decoder_close(nint decoder);

    // --- compositor
    [LibraryImport(Dll)] public static partial int lcm_compositor_create(uint flags, out nint compositor);
    [LibraryImport(Dll)] public static partial int lcm_compositor_set_input(nint compositor, int slot, nint frame);
    [LibraryImport(Dll)] public static partial int lcm_compositor_render_nv12(nint compositor, SceneDesc* a, SceneDesc* b, float mix, int w, int h, out nint frame);
    [LibraryImport(Dll)] public static partial int lcm_compositor_render_bgra(nint compositor, SceneDesc* a, SceneDesc* b, float mix, int w, int h, byte* dst, int dstStride);
    [LibraryImport(Dll)] public static partial int lcm_compositor_get_info(nint compositor, out CompositorInfo info);
    [LibraryImport(Dll)] public static partial void lcm_compositor_close(nint compositor);

    // --- virtual camera channel
    [LibraryImport(Dll, StringMarshalling = StringMarshalling.Utf16)] public static partial int lcm_vcam_writer_create(string channel, out nint writer);
    [LibraryImport(Dll)] public static partial int lcm_vcam_writer_write(nint writer, nint frame);
    [LibraryImport(Dll)] public static partial int lcm_vcam_writer_get_request(nint writer, out int width, out int height, out int active);
    [LibraryImport(Dll)] public static partial int lcm_vcam_writer_owner_busy(nint writer);
    [LibraryImport(Dll)] public static partial void lcm_vcam_writer_close(nint writer);
    [LibraryImport(Dll, StringMarshalling = StringMarshalling.Utf16)] public static partial int lcm_vcam_reader_create(string channel, int w, int h, out nint reader);
    [LibraryImport(Dll)] public static partial int lcm_vcam_reader_read(nint reader, int staleAfterMs, out int producerAlive, out nint frame);
    [LibraryImport(Dll)] public static partial long lcm_vcam_reader_sequence(nint reader);
    [LibraryImport(Dll)] public static partial void lcm_vcam_reader_close(nint reader);

    // --- virtual camera registration
    [LibraryImport(Dll)] public static partial int lcm_virtual_camera_source_registered();
    [LibraryImport(Dll, StringMarshalling = StringMarshalling.Utf16)] public static partial int lcm_virtual_camera_create(string name, int lifetime, int access, out nint camera);
    [LibraryImport(Dll)] public static partial void lcm_virtual_camera_close(nint camera);
    [LibraryImport(Dll, StringMarshalling = StringMarshalling.Utf16)] public static partial int lcm_virtual_camera_remove_system(string name, int access);

    public static string LastError()
    {
        var buf = stackalloc char[512];
        lcm_last_error_message(buf, 512);
        return new string(buf);
    }

    public static string FromFixed(char* p, int max)
    {
        var len = 0;
        while (len < max && p[len] != '\0') len++;
        return new string(p, 0, len);
    }

    public static void ToFixed(string s, char* p, int max)
    {
        var n = Math.Min(s.Length, max - 1);
        for (var i = 0; i < n; i++) p[i] = s[i];
        p[n] = '\0';
    }

    public static void Check(int hr, string what)
    {
        if (hr < 0) throw new NativeMediaException(what, hr, LastError());
    }

    public static string FourCC(uint v) => new([(char)(v & 0xFF), (char)((v >> 8) & 0xFF), (char)((v >> 16) & 0xFF), (char)((v >> 24) & 0xFF)]);
}
#pragma warning restore CA1401, CA5392, SYSLIB1054

public sealed class NativeMediaException : Exception
{
    public NativeMediaException(string what, int hresult, string detail)
        : base($"{what} failed (0x{hresult:X8}) {detail}".Trim())
    {
        HResult = hresult;
    }

    public NativeMediaException() { }
    public NativeMediaException(string message) : base(message) { }
    public NativeMediaException(string message, Exception inner) : base(message, inner) { }
}
