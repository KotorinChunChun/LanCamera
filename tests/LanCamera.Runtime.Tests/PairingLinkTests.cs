using System.Net;
using LanCamera.Core;
using LanCamera.Runtime.Media;
using LanCamera.Runtime.Native;
using LanCamera.Runtime.Net;
using LanCamera.Transport;

namespace LanCamera.Runtime.Tests;

/// <summary>v0.1.3: pairing by the QR code of the waiting PC. Loopback test profile and drawn pictures only; no camera.</summary>
public sealed class PairingLinkTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "lancamera-link-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private static readonly string Fingerprint = string.Concat(Enumerable.Range(0, 32).Select(i => (i * 7 + 0xF0 & 0xFF).ToString("X2")));

    private static PairingLink Sample(params string[] addresses) => new([.. addresses.Select(IPAddress.Parse)], 47600, "012345", Fingerprint);

    [Fact]
    public void Text_reads_back_and_fits_a_qr_code()
    {
        var link = Sample("192.168.100.100", "192.168.100.101", "192.168.100.102");
        var back = PairingLink.Parse(link.ToString());
        Assert.NotNull(back);
        Assert.Equal(link.Addresses, back.Addresses);
        Assert.Equal((47600, "012345", Fingerprint), (back.Port, back.Pin, back.FingerprintHex));
        Assert.InRange(QrCode.Encode(link.ToString()).Version, 1, 10);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("https://192.0.2.1:47602/#c=123456")]
    [InlineData("LANCAMERA:2?")]
    [InlineData("LANCAMERA:1?")]
    [InlineData("a=192.0.2.1", "a=example.com")]
    [InlineData("a=192.0.2.1", "a=1")]
    [InlineData("a=192.0.2.1", "a=")]
    [InlineData("a=192.0.2.1", "a=192.0.2.1,192.0.2.2,192.0.2.3,192.0.2.4")]
    [InlineData("n=47600", "n=0")]
    [InlineData("n=47600", "n=99999")]
    [InlineData("p=012345", "p=12345")]
    [InlineData("p=012345", "p=01234x")]
    [InlineData("f=", "f=A")]
    [InlineData("&n=", "&a=192.0.2.9&n=")]
    public void Other_texts_are_refused(string? text, string? instead = null) =>
        Assert.Null(PairingLink.Parse(instead is null ? text : Sample("192.0.2.1").ToString().Replace(text!, instead, StringComparison.Ordinal)));

    // ---- pictures

    /// <summary>Draws the code as a camera might see it: size, turn (degrees), slant, blur (box radius), dark and bright level, noise.</summary>
    private static byte[] Picture(string text, int width, int height, double module, double turn = 0, double slant = 0, int blur = 0, double dark = 20, double bright = 235, int noise = 0)
    {
        var qr = QrCode.Encode(text);
        var (sin, cos) = Math.SinCos(turn * Math.PI / 180);
        var grey = new double[width * height];
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
            {
                double sum = 0;
                foreach (var (ox, oy) in new[] { (0.25, 0.25), (0.75, 0.25), (0.25, 0.75), (0.75, 0.75) })
                {
                    double dx = x + ox - width / 2.0, dy = y + oy - height / 2.0;
                    var depth = 1 + slant * dx / width;
                    double u = (dx * cos + dy * sin) * depth / module + qr.Size / 2.0, v = (dy * cos - dx * sin) * depth / module + qr.Size / 2.0;
                    var inside = u >= 0 && v >= 0 && u < qr.Size && v < qr.Size;
                    var paper = u >= -4 && v >= -4 && u < qr.Size + 4 && v < qr.Size + 4;
                    sum += inside ? qr[(int)u, (int)v] ? dark : bright : paper ? bright : 90;
                }
                grey[y * width + x] = sum / 4;
            }
        if (blur > 0)
        {
            var from = grey;
            grey = new double[from.Length];
            for (var y = 0; y < height; y++)
                for (var x = 0; x < width; x++)
                {
                    double sum = 0;
                    var n = 0;
                    for (var j = Math.Max(0, y - blur); j <= Math.Min(height - 1, y + blur); j++)
                        for (var i = Math.Max(0, x - blur); i <= Math.Min(width - 1, x + blur); i++) { sum += from[j * width + i]; n++; }
                    grey[y * width + x] = sum / n;
                }
        }
        var random = new Random(5);
        var bgra = new byte[width * height * 4];
        for (var i = 0; i < grey.Length; i++)
        {
            var value = (byte)Math.Clamp(grey[i] + (noise == 0 ? 0 : random.Next(-noise, noise + 1)), 0, 255);
            bgra[i * 4] = bgra[i * 4 + 1] = bgra[i * 4 + 2] = value;
            bgra[i * 4 + 3] = 255;
        }
        return bgra;
    }

    [Theory]
    [InlineData(10, 0, 0, 0, 20, 235, 0)]
    [InlineData(3.5, 0, 0, 0, 20, 235, 0)]   // far away
    [InlineData(6, 17, 0, 0, 20, 235, 0)]    // turned
    [InlineData(6, 180, 0, 0, 20, 235, 0)]   // upside down
    [InlineData(7, 8, 0.35, 0, 20, 235, 0)]  // seen from the side
    [InlineData(8, 5, 0, 2, 20, 235, 0)]     // blurred
    [InlineData(6, 5, 0, 1, 20, 80, 8)]      // dark room
    [InlineData(6, 5, 0, 1, 140, 250, 12)]   // glaring screen
    public void Code_is_read_as_a_camera_sees_it(double module, double turn, double slant, int blur, double dark, double bright, int noise)
    {
        var text = Sample("192.168.100.100", "10.20.30.40").ToString();
        Assert.Equal(text, QrReader.Read(Picture(text, 1280, 720, module, turn, slant, blur, dark, bright, noise), 1280, 720));
    }

    [Fact]
    public void Picture_without_a_code_gives_nothing()
    {
        var bgra = new byte[640 * 360 * 4];
        new Random(3).NextBytes(bgra);
        Assert.Null(QrReader.Read(bgra, 640, 360));
        Assert.Null(QrReader.Read(new byte[640 * 360 * 4], 640, 360));
    }

    private sealed class DrawnFeed(byte[] bgra, int width, int height) : IFrameFeed, IDisposable
    {
        public string Key => "drawn";
        public long LastFrameTimestamp => 1;
        public long FrameCount { get; private set; }
        public int Users;
        public VideoFrame? AcquireLatest() { FrameCount++; return VideoFrame.FromBgra(bgra, width * 4, width, height); }
        public void Dispose() => Interlocked.Decrement(ref Users);
        public DrawnFeed Open() { Interlocked.Increment(ref Users); FrameCount = 1; return this; }
    }

    [Fact]
    public async Task Scanner_reads_from_a_feed_and_gives_it_back()
    {
        MediaLibrary.EnsureInitialized();
        var text = Sample("192.0.2.1").ToString();
        var feed = new DrawnFeed(Picture(text, 1920, 1080, 12, 4), 1920, 1080);
        var found = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var shown = 0;
        using (var scanner = new QrScanner(feed, feed.Open))
        {
            scanner.Found += t => found.TrySetResult(t);
            scanner.Picture += (_, w, h) => { if (w == 1280 && h == 720) Interlocked.Increment(ref shown); };
            scanner.Start();
            Assert.Equal(text, await found.Task.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Equal(1, feed.Users);
        }
        for (var i = 0; i < 200 && feed.Users != 0; i++) await Task.Delay(10);
        Assert.Equal(0, feed.Users);
        Assert.True(shown > 0);
    }

    // ---- pairing

    private async Task<LanCameraNode> StartAsync(string name)
    {
        var profile = new NodeProfile
        {
            Name = name, TestProfile = true, ControlPort = 0, MediaPort = 0, OutputChannel = null, RegisterVirtualCamera = false, PhysicalCamerasEnabled = false, DiscoveryEnabled = false,
        };
        var node = new LanCameraNode(Path.Combine(_dir, name), NodeProfile.LoadOrCreate(Path.Combine(_dir, name, "profile.json"), () => profile));
        await node.StartAsync();
        return node;
    }

    [Fact]
    public async Task Pairing_by_the_code_checks_the_certificate_first()
    {
        await using var waiting = await StartAsync("waiting");
        await using var other = await StartAsync("other");
        await using var here = await StartAsync("here");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var window = waiting.WaitForPairing();
        // About one code in a hundred can not be read from one particular still picture; a camera never holds that still.
        var code = waiting.PairingLinkText(window)!;
        var link = PairingLink.Parse(new[] { 0.0, 4, -7, 11 }.Select(turn => QrReader.Read(Picture(code, 1280, 720, 8, turn), 1280, 720)).First(t => t is not null))!;

        // The same address, but another PC answers there: its window is not touched.
        var others = other.WaitForPairing();
        var ex = await Assert.ThrowsAsync<PairingFailedException>(() => here.PairWithAsync(link with { Port = other.ControlEndPoint!.Port }, cts.Token));
        Assert.Equal("different-device", ex.Reason);
        Assert.Equal(PairingWindow.MaxAttempts, others.RemainingAttempts);
        Assert.Equal("same-device", (await Assert.ThrowsAsync<PairingFailedException>(() => waiting.PairWithAsync(link, cts.Token))).Reason);

        var peer = await here.PairWithAsync(link, cts.Token);
        Assert.Equal(waiting.Identity.DeviceId, peer.DeviceId);
        Assert.Equal(here.Identity.DeviceId, window.PairedPeer?.DeviceId);
        // Used once.
        Assert.Equal("pairing-closed", (await Assert.ThrowsAsync<PairingFailedException>(() => other.PairWithAsync(link, cts.Token))).Reason);
        for (var i = 0; i < 400 && !here.Peers().Any(p => p.Connected); i++) await Task.Delay(25);
        Assert.Contains(here.Peers(), p => p.Connected);
    }

    [Fact]
    public async Task Leaving_the_screen_ends_the_waiting()
    {
        await using var waiting = await StartAsync("waiting");
        await using var here = await StartAsync("here");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var link = PairingLink.Parse(waiting.PairingLinkText(waiting.WaitForPairing()))!;
        waiting.ClosePairing();
        Assert.Equal("pairing-closed", (await Assert.ThrowsAsync<PairingFailedException>(() => here.PairWithAsync(link, cts.Token))).Reason);
        Assert.Empty(waiting.Trust.Peers);
    }
}
