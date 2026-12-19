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

    public IReadOnlyList<DiscoveredDevice> Discovered => [.. _discovered.Values.OrderBy(d => d.Name, StringComparer.CurrentCulture)];

    /// <summary>Verifies an announcement: device id must match the certificate key, signature valid, time fresh.</summary>
    public static bool VerifyAnnouncement(Announcement a, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(a);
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
            RuntimeLog.Warn($"discovery unavailable: {ex.Message}");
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
                var a = new Announcement(1, Identity.DeviceId, Profile.Name, ControlEndPoint!.Port, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Identity.Certificate.RawData, []);
                a = a with { Signature = Identity.Sign(a.SignedBytes()) };
                var bytes = JsonSerializer.SerializeToUtf8Bytes(a);
                await _discovery!.SendAsync(bytes, target, ct).ConfigureAwait(false);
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
            if (r.Buffer.Length > 4096) continue;
            Announcement? a;
            try { a = JsonSerializer.Deserialize<Announcement>(r.Buffer); }
            catch (JsonException) { continue; }
            if (a is null || a.DeviceId == Identity.DeviceId || !VerifyAnnouncement(a, DateTimeOffset.UtcNow)) continue;
            var ep = new IPEndPoint(r.RemoteEndPoint.Address, a.ControlPort);
            var trusted = Trust.TryGet(a.DeviceId, out _);
            _discovered[a.DeviceId] = new DiscoveredDevice(a.DeviceId, a.Name, ep, trusted, DateTimeOffset.UtcNow);
            if (trusted) EnsureLink(a.DeviceId).AddEndpoint(ep);
        }
    }
}
