using System.Runtime.InteropServices;
using LanCamera.App;
using LanCamera.Runtime;
using LanCamera.Runtime.Net;
using Windows.Graphics.Capture;

namespace LanCamera.ScreenCheck;

// This check can capture only its own solid-colour test form. No input accepts a handle, title or screen.
internal static class Program
{
    [STAThread]
    private static void Main()
    {
        ApplicationConfiguration.Initialize();
        using var context = new ApplicationContext();
        using var target = new Form
        {
            Text = "画面共有の動作確認", ClientSize = new(640, 360), BackColor = Color.Green,
            FormBorderStyle = FormBorderStyle.None, ShowInTaskbar = false, StartPosition = FormStartPosition.CenterScreen,
        };
        target.Shown += async (_, _) =>
        {
            try { await CheckAsync(target); }
            catch (Exception ex) { Console.Error.WriteLine(ex); Environment.ExitCode = 1; }
            finally { target.Close(); context.ExitThread(); }
        };
        target.Show();
        Application.Run(context);
    }

    private static async Task CheckAsync(Form target)
    {
        if (!GraphicsCaptureSession.IsSupported()) throw new NotSupportedException("GraphicsCapture is unavailable");
        if (!WindowCapture.Exclude(target.Handle, out var old) || !WindowCapture.SetWindowDisplayAffinity(target.Handle, old))
            throw new InvalidOperationException("Unable to exclude and restore the test window");
        Console.WriteLine("PASS capture exclusion and restore");
        var root = Path.Combine(Path.GetTempPath(), "LanCamera-screen-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using var node = new LanCameraNode(root, new NodeProfile
            {
                Name = "画面試験", TestProfile = true, ControlPort = 0, MediaPort = 0,
                DiscoveryEnabled = false, PhysicalCamerasEnabled = false, RegisterVirtualCamera = false,
                OutputChannel = null, Role = NodeRole.Both,
            });
            await node.StartAsync();
            using var input = node.BeginScreenInput();
            var source = node.Sources.Find(input.Input.CameraKey)!;
            var item = OwnWindow(target);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(14));
            var run = Task.Run(() => WindowCapture.RunAsync(item, input, timeout.Token));
            try
            {
                async Task VerifyAsync(bool red)
                {
                    for (int i = 0; i < 100; i++)
                    {
                        if (run.IsCompleted) { await run; break; }
                        await Task.Delay(50);
                        using var frame = source.AcquireLatest();
                        if (frame is null || (red ? frame.Width >= frame.Height : frame.Width <= frame.Height)) continue;
                        var pixel = new byte[16];
                        frame.CopyToBgra(pixel, 8, 2, 2);
                        if (red ? pixel[2] > 170 && pixel[1] < 50 : pixel[1] > 85 && pixel[2] < 50)
                        {
                            Console.WriteLine($"PASS {(red ? "portrait" : "landscape")} {frame.Width}x{frame.Height}");
                            return;
                        }
                    }
                    throw new InvalidOperationException($"Unexpected frame, count {source.FrameCount}");
                }
                await VerifyAsync(false);
                var count = source.FrameCount;
                await Task.Delay(1200);
                if (source.FrameCount - count < 2) throw new InvalidOperationException("Static screen stalled");
                Console.WriteLine($"PASS static +{source.FrameCount - count}");
                target.ClientSize = new(359, 641);
                target.BackColor = Color.Red;
                await VerifyAsync(true);
                target.ClientSize = new(640, 360);
                target.BackColor = Color.Green;
                await VerifyAsync(false);
                target.ClientSize = new(361, 645);
                target.BackColor = Color.Red;
                await VerifyAsync(true);
                target.Close();
                await run.WaitAsync(TimeSpan.FromSeconds(3));
                Console.WriteLine("PASS window closed");
            }
            finally { await timeout.CancelAsync(); await run; }
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [ComImport, Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ICaptureInterop
    {
        nint CreateForWindow(nint window, in Guid iid);
    }

    private static GraphicsCaptureItem OwnWindow(Form target)
    {
        var api = GraphicsCaptureItem.As<ICaptureInterop>();
        var iid = new Guid("79C3F95B-31F7-4EC2-A464-632EF5D30760");
        var raw = api.CreateForWindow(target.Handle, in iid);
        try { return GraphicsCaptureItem.FromAbi(raw); }
        finally { Marshal.Release(raw); }
    }
}
