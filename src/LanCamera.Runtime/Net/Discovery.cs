using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using LanCamera.Transport;

namespace LanCamera.Runtime.Net;

/// <summary>Signed LAN announcement. Discovery only yields connection candidates; trust comes from pairing.</summary>
public sealed record Announcement(int V, string DeviceId, string Name, int ControlPort, long Time, byte[] Certificate, byte[] Signature)
{
    public byte[] SignedBytes() => Encoding.UTF8.GetBytes($"lancamera-announce-v1|{DeviceId}|{Name}|{ControlPort}|{Time}");
}

public sealed record DiscoveredDevice(string DeviceId, string Name, IPEndPoint ControlEndPoint, bool Trusted, DateTimeOffset LastSeen);

public sealed partial class LanCameraNode
{
    public static readonly IPAddress DiscoveryGroup = IPAddress.Parse("239.255.76.67");
    public const int DiscoveryPort = 47599;

    private UdpClient? _discovery;
    private CancellationTokenSource? _discoveryCts;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DiscoveredDevice> _discovered = new();
    private const int MaxDiscovered = 64;
    private readonly Dictionary<IPAddress, long> _lastFromAddress = []; // listen loop only
    private readonly Dictionary<string, long> _lastAnnouncementTime = []; // listen loop only

    private void PruneDiscovered()
    {
        var cutoff = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(2);
        foreach (var d in _discovered.Values.Where(d => d.LastSeen < cutoff || !d.Trusted).OrderBy(d => d.LastSeen).Take(Math.Max(1, _discovered.Count - MaxDiscovered + 8)))
        {
            _discovered.TryRemove(d.DeviceId, out _);
            _lastAnnouncementTime.Remove(d.DeviceId);
        }
    }

    /// <summary>Display names from the network: no control or bidirectional-override characters, at most 40.</summary>
    public static string SanitizeName(string? name)
    {
        var clean = new string((name ?? "").Where(c => !char.IsControl(c) && c is not ('\u200E' or '\u200F') && (c < '\u202A' || c > '\u202E') && (c < '\u2066' || c > '\u2069')).ToArray()).Trim();
        return clean.Length > 40 ? clean[..40] : clean;
    }

    public IReadOnlyList<DiscoveredDevice> Discovered => [.. _discovered.Values.OrderBy(d => d.Name, StringComparer.CurrentCulture)];

    /// <summary>Unregistered PCs announced within the last ten seconds (one announcement every three): the list of 「PC を追加」.</summary>
    public IReadOnlyList<DiscoveredDevice> PairingCandidates() => PairingCandidates(Discovered, id => Trust.TryGet(id, out _), DateTimeOffset.UtcNow);

    public static IReadOnlyList<DiscoveredDevice> PairingCandidates(IEnumerable<DiscoveredDevice> seen, Func<string, bool> isTrusted, DateTimeOffset now) =>
        [.. seen.Where(d => now - d.LastSeen < TimeSpan.FromSeconds(10) && !isTrusted(d.DeviceId))];

    /// <summary>Verifies an announcement: device id must match the certificate key, signature valid, time fresh.</summary>
    public static bool VerifyAnnouncement(Announcement a, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(a);
        // The packet is not authenticated: any member may be missing.
        if (a.DeviceId is null || a.Name is null || a.Certificate is null || a.Signature is null) return false;
        if (a.V != 1 || a.ControlPort is <= 0 or > 65535 || a.Name.Length > 64) return false;
        if (Math.Abs(now.ToUnixTimeSeconds() - a.Time) > 60) return false;
        try
        {
            using var cert = System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadCertificate(a.Certificate);
            if (DeviceIdentity.ComputeDeviceId(cert) != a.DeviceId) return false;
            return DeviceIdentity.Verify(a.Certificate, a.SignedBytes(), a.Signature);
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            return false;
        }
    }

    private void StartDiscovery()
    {
        // Test profiles never broadcast (security doc 1: 自動探索のブロードキャストを使わない).
        if (Profile.TestProfile || !Profile.DiscoveryEnabled) return;
        try
        {
            var udp = new UdpClient(AddressFamily.InterNetwork);
            udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            udp.Client.Bind(new IPEndPoint(IPAddress.Any, DiscoveryPort));
            udp.JoinMulticastGroup(DiscoveryGroup);
            udp.MulticastLoopback = false;
            _discovery = udp;
            _discoveryCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            _ = Task.Run(() => AnnounceLoop(_discoveryCts.Token));
            _ = Task.Run(() => ListenLoop(_discoveryCts.Token));
        }
        catch (SocketException ex)
        {
            RuntimeLog.Warn($"discovery unavailable: {RuntimeLog.Describe(ex)}");
        }
    }

    private void StopDiscovery()
    {
        _discoveryCts?.Cancel();
        _discovery?.Dispose();
        _discovery = null;
    }

    private async Task AnnounceLoop(CancellationToken ct)
    {
        var target = new IPEndPoint(DiscoveryGroup, DiscoveryPort);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await _discovery!.SendAsync(CreateAnnouncement(), target, ct).ConfigureAwait(false);
                await Task.Delay(TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
                try { await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
            }
        }
    }

    private async Task ListenLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            UdpReceiveResult r;
            try { r = await _discovery!.ReceiveAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { return; }
            OnAnnouncement(r.Buffer, r.RemoteEndPoint.Address);
        }
    }

    /// <summary>One received packet. Anything malformed is dropped: the search must go on.</summary>
    internal void OnAnnouncement(byte[] packet, IPAddress from)
    {
        if (packet.Length > 4096) return;
        // Unauthenticated input: at most one announcement per source address per second reaches the
        // (comparatively expensive) certificate parse and signature check.
        var nowTicks = Environment.TickCount64;
        if (_lastFromAddress.TryGetValue(from, out var prevTicks) && nowTicks - prevTicks < 1000) return;
        _lastFromAddress[from] = nowTicks;
        if (_lastFromAddress.Count > 1024) _lastFromAddress.Clear();
        Announcement? a;
        try { a = JsonSerializer.Deserialize<Announcement>(packet); }
        catch (JsonException) { return; }
        if (a is null || a.DeviceId == Identity.DeviceId || !VerifyAnnouncement(a, DateTimeOffset.UtcNow)) return;
        var ep = new IPEndPoint(from, a.ControlPort);
        var trusted = Trust.TryGet(a.DeviceId, out _);
        // Replays of a valid announcement (from spoofed addresses) carry the same time: only strictly newer
        // announcements may update the endpoint, so a replay cannot push the real endpoints out.
        if (_lastAnnouncementTime.TryGetValue(a.DeviceId, out var lastTime) && a.Time <= lastTime) return;
        _lastAnnouncementTime[a.DeviceId] = a.Time;
        if (!trusted && !_discovered.ContainsKey(a.DeviceId) && _discovered.Count >= MaxDiscovered) PruneDiscovered();
        if (!trusted && _discovered.Count >= MaxDiscovered) return;
        _discovered[a.DeviceId] = new DiscoveredDevice(a.DeviceId, SanitizeName(a.Name), ep, trusted, DateTimeOffset.UtcNow);
        if (trusted) EnsureLink(a.DeviceId).AddEndpoint(ep, LanCamera.Core.EndpointSource.Discovery);
    }

    internal byte[] CreateAnnouncement()
    {
        var a = new Announcement(1, Identity.DeviceId, Profile.Name, ControlEndPoint!.Port, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Identity.Certificate.RawData, []);
        return JsonSerializer.SerializeToUtf8Bytes(a with { Signature = Identity.Sign(a.SignedBytes()) });
    }
}
