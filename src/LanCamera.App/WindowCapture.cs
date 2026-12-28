using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using LanCamera.Runtime.Net;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using Windows.Graphics.Imaging;

namespace LanCamera.App;

/// <summary>Capture the picked surface only. No desktop screenshot fallback for an obscured or closed window.</summary>
internal static partial class WindowCapture
{
    private const DirectXPixelFormat Format = DirectXPixelFormat.B8G8R8A8UIntNormalized;

    internal static async Task RunAsync(GraphicsCaptureItem item, ScreenInput input, CancellationToken cancellation)
    {
        using var ended = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        void Closed(GraphicsCaptureItem sender, object args)
        {
            try { ended.Cancel(); }
            catch (ObjectDisposedException) { } // the user stopped sharing at the same time
        }
        item.Closed += Closed;
        try
        {
            using var device = CreateDevice();
            var size = item.Size;
            CheckSize(size);
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(33));
            while (!ended.IsCancellationRequested)
            {
                using var pool = Direct3D11CaptureFramePool.CreateFreeThreaded(device, Format, 2, size);
                using var session = pool.CreateCaptureSession(item);
                session.IsCursorCaptureEnabled = true;
                session.StartCapture();
                size = await ReadUntilRefreshAsync(pool, device, size, timer, input, ended.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ended.IsCancellationRequested) { }
        finally { item.Closed -= Closed; }
    }

    // A static window can finish repainting before Recreate has allocated the new surfaces.
    // If no frame follows, restarting on the SAME item requests a complete frame without reading the desktop.
    private static async Task<SizeInt32> ReadUntilRefreshAsync(Direct3D11CaptureFramePool pool, IDirect3DDevice device,
        SizeInt32 size, PeriodicTimer timer, ScreenInput input, CancellationToken cancellation)
    {
        long resizedAt = 0;
        byte[]? pixels = null;
        long last = 0;
        while (await timer.WaitForNextTickAsync(cancellation).ConfigureAwait(false))
        {
            SizeInt32 next;
            using (var frame = pool.TryGetNextFrame())
            {
                if (frame is null)
                {
                    if (resizedAt != 0 && Stopwatch.GetElapsedTime(resizedAt).TotalMilliseconds >= 350) return size;
                    // Some drivers emit frames only when a pixel changes. Keep a static slide alive.
                    if (pixels is not null && Stopwatch.GetElapsedTime(last).TotalMilliseconds >= 350)
                    {
                        input.Push(pixels, size.Width * 4, size.Width, size.Height);
                        last = Stopwatch.GetTimestamp();
                    }
                    continue;
                }
                next = frame.ContentSize;
                if (next.Width < 2 || next.Height < 2) { pixels = null; resizedAt = 0; continue; }
                if (size.Width == next.Width && size.Height == next.Height)
                {
                    using var surface = frame.Surface;
                    using var bitmap = await SoftwareBitmap.CreateCopyFromSurfaceAsync(surface);
                    if (bitmap.PixelWidth != size.Width || bitmap.PixelHeight != size.Height) continue;
                    pixels ??= GC.AllocateUninitializedArray<byte>(checked(size.Width * size.Height * 4));
                    bitmap.CopyToBuffer(pixels.AsBuffer());
                    cancellation.ThrowIfCancellationRequested();
                    resizedAt = 0;
                    input.Push(pixels, size.Width * 4, size.Width, size.Height);
                    last = Stopwatch.GetTimestamp();
                    continue;
                }
            }
            // Do not publish a clipped frame or the unfilled padding of a resized surface.
            CheckSize(next);
            pixels = null;
            size = next;
            pool.Recreate(device, Format, 2, size);
            resizedAt = Stopwatch.GetTimestamp();
        }
        return size;
    }

    private static void CheckSize(SizeInt32 size)
    {
        if (size.Width is < 2 or > 8192 || size.Height is < 2 or > 8192)
            throw new InvalidOperationException("画面のサイズが対応範囲外です。");
    }

    internal static bool Exclude(nint window, out uint previous)
    {
        // Only used on our own windows. Reading their default (none) can fail on a non-layered HWND.
        if (!GetWindowDisplayAffinity(window, out previous)) previous = 0;
        return SetWindowDisplayAffinity(window, 0x11); // WDA_EXCLUDEFROMCAPTURE
    }

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetWindowDisplayAffinity(nint hwnd, out uint affinity);

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool SetWindowDisplayAffinity(nint hwnd, uint affinity);

    private static IDirect3DDevice CreateDevice()
    {
        // BGRA support. Prefer hardware and allow Windows' WARP on a remote desktop.
        const uint flags = 0x20, sdk = 7;
        int hr = D3D11CreateDevice(0, 1, 0, flags, 0, 0, sdk, out var device, 0, 0);
        if (hr < 0) Marshal.ThrowExceptionForHR(D3D11CreateDevice(0, 5, 0, flags, 0, 0, sdk, out device, 0, 0));
        nint dxgi = 0, inspectable = 0;
        try
        {
            var iid = new Guid("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(device, in iid, out dxgi));
            Marshal.ThrowExceptionForHR(CreateDirect3D11DeviceFromDXGIDevice(dxgi, out inspectable));
            return WinRT.MarshalInterface<IDirect3DDevice>.FromAbi(inspectable);
        }
        finally
        {
            if (inspectable != 0) Marshal.Release(inspectable);
            if (dxgi != 0) Marshal.Release(dxgi);
            Marshal.Release(device);
        }
    }

    [LibraryImport("d3d11.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int D3D11CreateDevice(nint adapter, int type, nint software, uint flags,
        nint levels, uint count, uint sdk, out nint device, nint level, nint context);

    [LibraryImport("d3d11.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int CreateDirect3D11DeviceFromDXGIDevice(nint device, out nint result);
}
