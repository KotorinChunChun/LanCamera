using System.Diagnostics;
using System.Text.Json;
using LanCamera.Core;
using LanCamera.Runtime.Media;
using LanCamera.Runtime.Native;

namespace LanCamera.Cli;

/// <summary>Offline capture -> compositor -> private inspector. No sockets, camera registration or frame files.</summary>
internal static class LocalCheck
{
    public static int Run(string[] args)
    {
        if (args.Length > 1 || (args.Length == 1 && args[0] != "--physical"))
            throw new ArgumentException("local-check [--physical]");
        var physical = args.Length == 1;
        MediaLibrary.EnsureInitialized();
        using var sources = new LocalSourceManager(!physical, [], 0x440000000);
        LocalSource source;
        if (physical)
        {
            sources.RefreshCameras();
            var eligible = sources.Sources.Where(s => s.Present && s.Descriptor.Kind == CameraKind.Physical && s.Descriptor.Origin == InputOrigin.PhysicalCamera).ToList();
            if (eligible.Count != 1) throw new InvalidOperationException("測定には物理カメラを1台接続してください。");
            source = eligible.Single();
        }
        else
        {
            VerifyResize();
            source = sources.AddTestSource(new TestSourceSpec(1, 3840, 2160, 30, 0x2401, "4K"));
        }

        var channel = "LanCamera.Test.Local." + Guid.NewGuid().ToString("N");
        var input = new InputRef("local", source.Key);
        var preview = new Scene("camera", "直結", LayoutKind.Single, Layouts.Build(LayoutKind.Single, [input]), Transition.Cut);
        var sw = new Switcher(preview, null, i => i == input && source.LastFrameTimestamp != 0);
        using var inspector = new VirtualCameraInspector(channel, 1920, 1080);
        using var engine = new CompositionEngine(sw, new CompositionOptions { OutputChannel = channel });
        using var proc = Process.GetCurrentProcess();
        engine.RegisterFeed(input, source);
        engine.Start();
        var timer = Stopwatch.StartNew();
        using var lease = source.Acquire();
        var firstMs = -1d;
        var lat = new RollingStats();
        var startCpu = proc.TotalProcessorTime;
        long count = 0, wrongSize = 0, missing = 0, invalid = 0, newCaptures = 0, lastCapture = 0;
        double? edge = null;
        while (timer.Elapsed.TotalSeconds < 10)
        {
            if (firstMs >= 0 && timer.Elapsed.TotalMilliseconds - firstMs >= 4000) break;
            using var frame = inspector.Read(500, out var alive);
            if (frame == null) { Thread.Sleep(1); continue; }
            if (!alive || frame.IsPlaceholder || frame.Capture100ns <= 0 || source.FrameCount == 0)
            {
                if (firstMs >= 0) missing++;
                continue;
            }
            if (firstMs < 0)
            {
                firstMs = timer.Elapsed.TotalMilliseconds;
                startCpu = proc.TotalProcessorTime;
            }
            count++;
            if (frame.Width != 1920 || frame.Height != 1080) wrongSize++;
            if (!physical && frame.ReadMeter() is not { Valid: true, SourceTag: 0x2401 }) invalid++;
            if (lastCapture != frame.Capture100ns) newCaptures++;
            lastCapture = frame.Capture100ns;
            lat.Add((MediaLibrary.Now100ns() - lastCapture) / 10000d);
            if (count == 15) edge = EdgeEnergy(frame);
        }
        if (count == 0) throw new InvalidOperationException("直結出力を取得できませんでした。" + source.Status + " " + engine.LastError);
        var duration = timer.Elapsed.TotalMilliseconds - firstMs;
        var cpu = (proc.TotalProcessorTime - startCpu).TotalMilliseconds * 100 / (Environment.ProcessorCount * duration);
        var latency = lat.Summary();
        var stats = source.CaptureStats;
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            physical, source = stats?.Subtype ?? "test", inputWidth = stats?.Width ?? 3840, inputHeight = stats?.Height ?? 2160,
            nominal = stats?.NominalFps, measured = stats?.MeasuredFps, dropped = stats?.Dropped, candidates = stats?.CandidateCount, reason = stats?.Reason,
            firstMs, count, newCaptures, wrongSize, missing, invalid, edge, outputFps = 1000 * (count - 1) / duration,
            p50 = latency.P50, p95 = latency.P95, cpu, hardware = engine.Stats().GpuHardware,
        }));
        return newCaptures >= 30 && missing + invalid + wrongSize == 0 && (!physical || stats is { State: CaptureState.Running }) ? 0 : 1;
    }

    private static double EdgeEnergy(VideoFrame frame)
    {
        var pixels = new byte[frame.Width * frame.Height * 4];
        try
        {
            frame.CopyToBgra(pixels, frame.Width * 4, frame.Width, frame.Height);
            long sum = 0;
            for (var y = 0; y < frame.Height; y++)
                for (var x = 1; x < frame.Width; x++)
                {
                    var i = (y * frame.Width + x) * 4 + 1;
                    sum += Math.Abs(pixels[i] - pixels[i - 4]);
                }
            return sum / (double)((frame.Width - 1) * frame.Height);
        }
        finally { Array.Clear(pixels); }
    }

    private static void VerifyResize()
    {
        using var scaler = new FrameScaler();
        using var gen = new TestPatternGenerator(3840, 2160, 30, 0x2401, 1, "4K", false);
        using var alternate = new TestPatternGenerator(1280, 720, 30, 0x2402, 2, "720", false);
        for (var i = 1; i <= 4; i++)
        {
            using var full = gen.Render(i);
            using var other = alternate.Render(i);
            using var hd = scaler.Scale(full, 1920, 1080);
            using var small = scaler.Scale(full, 1280, 720);
            using var crop = scaler.Scale(full, 1920, 1080, new RectF(.25f, .25f, .5f, .5f));
            using var resized = scaler.Scale(other, 1920, 1080);
            using var back = scaler.Scale(full, 3840, 2160);
            if (hd.ReadMeter() is not { Valid: true, SourceTag: 0x2401 } || small.ReadMeter() is not { Valid: true, SourceTag: 0x2401 }
                || resized.ReadMeter() is not { Valid: true, SourceTag: 0x2402 } || back.ReadMeter() is not { Valid: true, SourceTag: 0x2401 }
                || crop.Width != 1920 || crop.Height != 1080 || crop.Capture100ns != full.Capture100ns || EdgeEnergy(crop) <= 0)
                throw new InvalidOperationException("縮小・切り出し・入力切替に失敗しました。");
        }
    }
}
