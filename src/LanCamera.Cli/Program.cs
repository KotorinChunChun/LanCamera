using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LanCamera.Core;
using LanCamera.Runtime;
using LanCamera.Runtime.Native;
using LanCamera.Runtime.Net;

namespace LanCamera.Cli;

/// <summary>
/// lancam — headless LanCamera host for tests and automation.
///   lancam devices                       list cameras, kinds and formats
///   lancam node --data DIR [options]     run a logical terminal; JSON commands on stdin, JSON events on stdout
///   lancam inspect --channel NAME        consume a program output channel and measure it via the barcode
/// </summary>
internal static class Program
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false, NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals, Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } };
    private static readonly object OutGate = new();

    private static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        if (args.Length == 0) return Usage();
        try
        {
            return args[0] switch
            {
                "devices" => Devices(),
                "local-check" => LocalCheck.Run(args[1..]),
                "node" => await NodeAsync(args[1..]).ConfigureAwait(false),
                "inspect" => Inspect(args[1..]),
                "lab" => await Lab.RunAsync(args[1..]).ConfigureAwait(false),
                "version" => Print("LanCamera v0.1.13"),
                _ => Usage(),
            };
        }
        catch (PortUnavailableException ex)
        {
            Console.Error.WriteLine($"error: {ex.Message}");
            return 3;
        }
        catch (Exception ex) when (ex is NativeMediaException or DllNotFoundException or InvalidOperationException or ArgumentException)
        {
            Console.Error.WriteLine($"error: {ex.Message}");
            return 2;
        }
    }

    private static int Print(string s)
    {
        Console.WriteLine(s);
        return 0;
    }

    private static int Usage()
    {
        Console.WriteLine("lancam local-check [--physical]   offline 4K pattern or a single physical camera");
        Console.WriteLine("lancam devices | node --data DIR [--name N] [--role sender|receiver|both] [--instant] [--auto-use] [--ask-send] [--test] [--control-port P] [--media-port P] [--remote-port P] [--test-source W:H:FPS:LABEL]... [--output CHANNEL|none] [--no-cameras] [--broker URL --broker-cert CER] | inspect --channel NAME [--width W --height H] [--seconds S] [--region x,y,w,h]");
        return 1;
    }

    private static string? Opt(string[] a, string name) => Array.IndexOf(a, name) is var i and >= 0 && i + 1 < a.Length ? a[i + 1] : null;
    private static IEnumerable<string> Opts(string[] a, string name) { for (var i = 0; i < a.Length - 1; i++) if (a[i] == name) yield return a[i + 1]; }
    private static bool Flag(string[] a, string name) => a.Contains(name);

    private static int Devices()
    {
        foreach (var d in CaptureDevices.Enumerate())
        {
            var key = d.Kind == CameraKind.Physical && d.HardwareKey.Length > 0 ? CameraKeys.ForPhysical(d.HardwareKey) : "-";
            Console.WriteLine($"{d.Kind,-10} {key,-16} {d.Name}");
            if (d.Kind != CameraKind.Physical) continue;
            foreach (var g in CaptureDevices.Formats(d.Id).GroupBy(f => f.Subtype))
                Console.WriteLine($"    {g.Key}: {string.Join(", ", g.Select(f => $"{f.Width}x{f.Height}@{f.Fps:0.#}").Distinct())}");
        }
        return 0;
    }

    private static void Emit(string evt, object body)
    {
        var node = JsonSerializer.SerializeToNode(body, Json) as JsonObject ?? [];
        node["event"] = evt;
        lock (OutGate) Console.WriteLine(node.ToJsonString());
    }

    private static async Task<int> NodeAsync(string[] a)
    {
        var data = Opt(a, "--data") ?? throw new ArgumentException("--data is required");
        var test = Flag(a, "--test");
        var role = Enum.Parse<NodeRole>(Opt(a, "--role") ?? "both", ignoreCase: true);
        var output = Opt(a, "--output");
        var tests = Opts(a, "--test-source").Select((s, i) =>
        {
            var p = s.Split(':', 4);
            return new TestSourceSettings(i + 1, int.Parse(p[0]), int.Parse(p[1]), int.Parse(p[2]), p.Length > 3 ? p[3] : $"TEST{i + 1}");
        }).ToList();
        Directory.CreateDirectory(data);
        RuntimeLog.Configure(Path.Combine(data, "logs"), "node");
        var profilePath = Path.Combine(data, "profile.json");
        var profile = NodeProfile.LoadForStart(profilePath, test, () => new NodeProfile());
        profile = profile with
        {
            Name = Opt(a, "--name") ?? profile.Name,
            Role = role,
            // Test scripts state what they want: without these flags the program changes only by take/cut.
            ConfirmBeforeProgram = !Flag(a, "--instant") && (test || profile.ConfirmBeforeProgram),
            AutoUseReceived = Flag(a, "--auto-use") || (!test && profile.AutoUseReceived),
            TestSourcesAllowed = !Flag(a, "--ask-send"),
            TestProfile = test || profile.TestProfile,
            ControlPort = int.TryParse(Opt(a, "--control-port"), out var cp) ? cp : (test ? 0 : profile.ControlPort),
            MediaPort = int.TryParse(Opt(a, "--media-port"), out var mp) ? mp : (test ? 0 : profile.MediaPort),
            RemotePort = int.TryParse(Opt(a, "--remote-port"), out var rp) ? rp : profile.RemotePort,
            TestSources = tests.Count > 0 ? tests : profile.TestSources,
            OutputChannel = output is null ? profile.OutputChannel : (output == "none" ? null : output),
            PhysicalCamerasEnabled = !Flag(a, "--no-cameras") && profile.PhysicalCamerasEnabled,
            RemoteControlEnabled = Flag(a, "--remote") || profile.RemoteControlEnabled,
            RemoteInsecureLoopbackHttp = Flag(a, "--remote-http"),
            Broker = Opt(a, "--broker") is { } url ? new BrokerSettings { Enabled = true, Url = url, PinnedCertificatePath = Opt(a, "--broker-cert") } : profile.Broker,
        };
        profile = profile.Validate();
        profile.Save(profilePath);
        await using var node = new LanCameraNode(data, profile);
        await node.StartAsync().ConfigureAwait(false);
        var host = new NodeHost(node);
        await host.StartAsync().ConfigureAwait(false);
        Emit("started", new
        {
            node.Identity.DeviceId,
            Name = node.Profile.Name,
            Control = node.ControlEndPoint?.ToString(),
            Media = node.MediaEndPoint?.ToString(),
            Remote = host.RemoteUrl,
            RemoteError = host.RemoteError,
            Sources = node.Sources.Sources.Select(s => new { s.Key, s.DisplayName, Origin = s.Descriptor.Origin.ToString(), s.Descriptor.ExplicitlyAllowed }),
        });
        var stop = new TaskCompletionSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.TrySetResult(); };
        var reader = Task.Run(async () =>
        {
            string? line;
            while ((line = await Console.In.ReadLineAsync().ConfigureAwait(false)) is not null)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    var cmd = JsonNode.Parse(line)!.AsObject();
                    var result = await host.ExecuteAsync(cmd).ConfigureAwait(false);
                    if (result is "quit") { stop.TrySetResult(); return; }
                    Emit("result", new { Id = cmd["id"]?.GetValue<string>(), Result = result });
                }
                catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException or FormatException or KeyNotFoundException or NullReferenceException or IOException or Transport.TransportAuthenticationException or Transport.TransportProtocolException or Transport.PairingFailedException or OperationCanceledException or TimeoutException)
                {
                    Emit("error", new { Message = ex.Message, Type = ex.GetType().Name });
                }
            }
            stop.TrySetResult();
        });
        await stop.Task.ConfigureAwait(false);
        await host.DisposeAsync().ConfigureAwait(false);
        Emit("stopped", new { });
        return 0;
    }

    /// <summary>Consumes a program channel (Local\) like the virtual camera would and measures it.</summary>
    private static int Inspect(string[] a)
    {
        var channel = Opt(a, "--channel") ?? throw new ArgumentException("--channel is required");
        var w = int.Parse(Opt(a, "--width") ?? "1920");
        var h = int.Parse(Opt(a, "--height") ?? "1080");
        var seconds = double.Parse(Opt(a, "--seconds") ?? "10", System.Globalization.CultureInfo.InvariantCulture);
        var regions = Opts(a, "--region").Select(r => r.Split(',').Select(v => float.Parse(v, System.Globalization.CultureInfo.InvariantCulture)).ToArray())
            .Select(v => new Core.RectF(v[0], v[1], v[2], v[3])).ToList();
        if (regions.Count == 0) regions.Add(Core.RectF.Full);
        using var reader = new VirtualCameraInspector(channel, w, h);
        Emit("inspect-ready", new { channel, w, h });
        var sw = Stopwatch.StartNew();
        long frames = 0, placeholder = 0;
        var perRegion = regions.Select(_ => new RegionStats()).ToArray();
        long maxGapMs = 0;
        var lastFrame = Stopwatch.GetTimestamp();
        while (sw.Elapsed.TotalSeconds < seconds)
        {
            using var f = reader.Read(500, out var alive);
            if (f is null) { Thread.Sleep(2); continue; }
            var now = Stopwatch.GetTimestamp();
            maxGapMs = Math.Max(maxGapMs, (long)Stopwatch.GetElapsedTime(lastFrame, now).TotalMilliseconds);
            lastFrame = now;
            frames++;
            if (f.IsPlaceholder) placeholder++;
            for (var i = 0; i < regions.Count; i++)
            {
                var m = f.ReadMeter(regions[i]);
                perRegion[i].Add(m, MediaLibrary.Now100ns());
            }
        }
        Emit("inspect-result", new
        {
            channel,
            frames,
            fps = frames / sw.Elapsed.TotalSeconds,
            placeholder,
            maxGapMs,
            regions = regions.Select((r, i) => perRegion[i].Summary(r)).ToList(),
        });
        return 0;
    }

    private sealed class RegionStats
    {
        private readonly List<double> _lat = [];
        private readonly Dictionary<uint, long> _tags = [];
        private long _valid, _invalid, _repeats, _skips, _lastSeq = -1;

        public void Add(MeterReading m, long now100ns)
        {
            if (!m.Valid) { _invalid++; return; }
            _valid++;
            _tags[m.SourceTag] = _tags.GetValueOrDefault(m.SourceTag) + 1;
            if (m.Sequence == _lastSeq) _repeats++;
            else
            {
                if (_lastSeq >= 0 && m.Sequence > _lastSeq + 1) _skips += m.Sequence - _lastSeq - 1;
                _lat.Add((now100ns - m.Capture100ns) / 10_000.0);
            }
            _lastSeq = m.Sequence;
        }

        public object Summary(Core.RectF r)
        {
            var s = _lat.Order().ToArray();
            double P(double q) => s.Length == 0 ? double.NaN : s[Math.Min(s.Length - 1, (int)(s.Length * q))];
            return new { region = $"{r.X},{r.Y},{r.W},{r.H}", valid = _valid, invalid = _invalid, repeats = _repeats, skipped = _skips, tags = _tags.ToDictionary(k => k.Key.ToString("X4", System.Globalization.CultureInfo.InvariantCulture), k => k.Value), latencyP50 = P(0.5), latencyP95 = P(0.95), latencyMax = s.Length == 0 ? double.NaN : s[^1] };
        }
    }
}
