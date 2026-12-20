using System.Diagnostics;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using LanCamera.Broker.Client;

namespace LanCamera.Runtime.Net;

/// <summary>Content of a broker-relayed hint: where the sender's control listener can be reached directly.</summary>
public sealed record ConnectHint(IReadOnlyList<string> Endpoints, string Fingerprint);

public sealed partial class LanCameraNode
{
    public const string HintContentType = "application/vnd.lancamera.connect-hint+json";

    private BrokerClient? _broker;
    private readonly ReplayCache _replay = new();
    private long _lastHint;

    public BrokerState BrokerState => _broker?.State ?? BrokerState.Disabled;
    public long BrokerHintsSent { get; private set; }
    public long BrokerHintsAccepted { get; private set; }
    public long BrokerHintsRejected { get; private set; }

    /// <summary>
    /// Optional, disabled by default. When disabled no broker client exists, so there is no name resolution or
    /// traffic to the broker at all (S07). The broker only relays signed hints; identity and permissions are
    /// checked end-to-end against the local trust store, and video never passes the broker.
    /// </summary>
    private async Task StartBrokerAsync()
    {
        var b = Profile.Broker;
        if (!b.Enabled || string.IsNullOrEmpty(b.Url)) return;
        Func<X509Certificate2, bool>? validator = null;
        if (!string.IsNullOrEmpty(b.PinnedCertificatePath))
            validator = BrokerClientOptions.PinCertificate(X509CertificateLoader.LoadCertificateFromFile(b.PinnedCertificatePath));
        _broker = new BrokerClient(new BrokerClientOptions
        {
            ServerUri = new Uri(b.Url),
            DeviceId = Identity.DeviceId,
            PublicKeySpki = Identity.Certificate.PublicKey.ExportSubjectPublicKeyInfo(),
            Sign = Identity.Sign,
            ServerCertificateValidator = validator,
        });
        _broker.Delivered += OnBrokerDelivered;
        _broker.StateChanged += (s, r) =>
        {
            RuntimeLog.Info($"broker state={s} reason={r}");
            if (s == BrokerState.Online) _lastHint = 0;
            Changed?.Invoke();
        };
        await _broker.StartAsync(_cts.Token).ConfigureAwait(false);
    }

    private async Task StopBrokerAsync()
    {
        if (_broker is not null) await _broker.DisposeAsync().ConfigureAwait(false);
        _broker = null;
    }

    /// <summary>Every 10 s while online: send a hint to each trusted peer we are not connected to.</summary>
    private void BrokerTick()
    {
        if (_broker is null || _broker.State != BrokerState.Online) return;
        if (_lastHint != 0 && Stopwatch.GetElapsedTime(_lastHint) < TimeSpan.FromSeconds(10)) return;
        _lastHint = Stopwatch.GetTimestamp();
        var endpoints = LocalControlEndpoints();
        var content = JsonSerializer.SerializeToUtf8Bytes(new ConnectHint(endpoints, Identity.FingerprintHex));
        foreach (var peer in Trust.Peers.Where(p => Session(p.DeviceId) is null))
        {
            var requestId = Guid.NewGuid().ToString("N");
            var sealedPayload = EnvelopeCodec.Seal(Identity.DeviceId, peer.DeviceId, requestId, DateTimeOffset.UtcNow.AddSeconds(30), HintContentType, content, Identity.Sign);
            _ = SendHintAsync(peer.DeviceId, requestId, sealedPayload);
        }
    }

    private async Task SendHintAsync(string to, string requestId, byte[] payload)
    {
        try
        {
            var r = await _broker!.SendAsync(to, requestId, payload, TimeSpan.FromSeconds(30), _cts.Token).ConfigureAwait(false);
            if (r.Accepted) BrokerHintsSent++;
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or InvalidOperationException or ObjectDisposedException)
        {
            RuntimeLog.Warn($"broker send failed: {ex.GetType().Name}");
        }
    }

    private List<string> LocalControlEndpoints()
    {
        var port = ControlEndPoint!.Port;
        if (Profile.TestProfile) return [$"127.0.0.1:{port}"];
        return NetworkInventory.Enumerate()
            .Where(i => i.IsUp && i.Type is Core.LocalLinkType.Ethernet or Core.LocalLinkType.WiFi or Core.LocalLinkType.WiFiDirect)
            .SelectMany(i => i.Addresses)
            .Where(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
            .Select(a => $"{a}:{port}")
            .Take(6)
            .ToList();
    }

    private void OnBrokerDelivered(string from, string requestId, byte[] payload)
    {
        var result = EnvelopeCodec.Open(payload, Identity.DeviceId, VerifyFromTrusted, _replay, DateTimeOffset.UtcNow);
        if (!result.IsValid || result.Envelope!.From != from || result.Envelope.ContentType != HintContentType)
        {
            BrokerHintsRejected++;
            RuntimeLog.Info($"broker hint rejected status={result.Status}");
            return;
        }
        ConnectHint? hint;
        try { hint = JsonSerializer.Deserialize<ConnectHint>(result.Envelope.Content); }
        catch (JsonException) { BrokerHintsRejected++; return; }
        if (hint?.Endpoints is not { Count: > 0 and <= 6 } || !Trust.TryGet(from, out var peer) || !string.Equals(peer!.FingerprintHex, hint.Fingerprint, StringComparison.OrdinalIgnoreCase))
        {
            BrokerHintsRejected++;
            return;
        }
        var link = EnsureLink(from);
        var accepted = false;
        foreach (var e in hint.Endpoints)
        {
            if (string.IsNullOrEmpty(e) || !IPEndPoint.TryParse(e, out var ep) || ep.Port <= 0) continue;
            if (Profile.TestProfile && !IPAddress.IsLoopback(ep.Address)) continue; // never leave the PC in tests
            if (ep.Address.Equals(IPAddress.Any) || ep.Address.Equals(IPAddress.Broadcast)) continue;
            link.AddEndpoint(ep, Core.EndpointSource.Broker);
            accepted = true;
        }
        if (accepted) BrokerHintsAccepted++;
        else BrokerHintsRejected++;
    }

    private bool VerifyFromTrusted(string from, ReadOnlySpan<byte> data, ReadOnlySpan<byte> signature)
    {
        if (!Trust.TryGet(from, out var peer) || peer!.CertificateDer is not { Length: > 0 } der) return false;
        return Transport.DeviceIdentity.Verify(der, data, signature);
    }
}
