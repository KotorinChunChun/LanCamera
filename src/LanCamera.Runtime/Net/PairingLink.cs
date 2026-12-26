using System.Globalization;
using System.Net;
using System.Net.Sockets;
using LanCamera.Transport;

namespace LanCamera.Runtime.Net;

/// <summary>
/// Content of the QR code on the waiting PC: where it can be reached, its newest PIN, and its certificate, so that the PIN
/// is only used with the PC whose screen was read. Never log it.
/// </summary>
public sealed record PairingLink(IReadOnlyList<IPAddress> Addresses, int Port, string Pin, string FingerprintHex)
{
    private const string Prefix = "LANCAMERA:1?";
    public const int MaxAddresses = 3;

    public override string ToString() =>
        $"{Prefix}a={string.Join(',', Addresses)}&n={Port.ToString(CultureInfo.InvariantCulture)}&p={Pin}&f={Convert.ToBase64String(Convert.FromHexString(FingerprintHex)).TrimEnd('=').Replace('+', '-').Replace('/', '_')}";

    public static PairingLink? Parse(string? text)
    {
        if (text is null || text.Length > 300 || !text.StartsWith(Prefix, StringComparison.Ordinal)) return null;
        var parts = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var part in text[Prefix.Length..].Split('&'))
        {
            var at = part.IndexOf('=', StringComparison.Ordinal);
            if (at < 1 || !parts.TryAdd(part[..at], part[(at + 1)..])) return null;
        }
        if (!parts.TryGetValue("a", out var a) || !parts.TryGetValue("n", out var n) || !parts.TryGetValue("p", out var pin) || !parts.TryGetValue("f", out var f)) return null;
        var addresses = new List<IPAddress>();
        foreach (var one in a.Split(','))
        {
            // The round trip refuses short and octal forms.
            if (!IPAddress.TryParse(one, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork || ip.ToString() != one) return null;
            addresses.Add(ip);
        }
        if (addresses.Count > MaxAddresses) return null;
        if (!int.TryParse(n, NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port is < 1 or > 65535) return null;
        if (pin.Length != 6 || !pin.All(char.IsAsciiDigit) || f.Length != 43) return null;
        var hash = new byte[32];
        return Convert.TryFromBase64String(f.Replace('-', '+').Replace('_', '/') + "=", hash, out var length) && length == hash.Length
            ? new PairingLink(addresses, port, pin, Convert.ToHexString(hash)) : null;
    }
}

public sealed partial class LanCameraNode
{
    private static readonly TimeSpan PinLifetime = TimeSpan.FromMinutes(10), PinRenewal = TimeSpan.FromMinutes(5);

    /// <summary>Waits for other PCs until <see cref="ClosePairing"/>: a PIN lasts ten minutes and a new one is added every five.</summary>
    public PairingWindow WaitForPairing() => _listener!.Pairing.Open(PinLifetime, PeerPermissions.ViewStreams | PeerPermissions.Ptz, PinRenewal);

    /// <summary>Text of the QR code for the newest PIN; null while this PC has no address.</summary>
    public string? PairingLinkText(PairingWindow window)
    {
        ArgumentNullException.ThrowIfNull(window);
        var addresses = NodeHost.LanAddresses(Profile).Take(PairingLink.MaxAddresses).ToList();
        return addresses.Count == 0 || ControlEndPoint is not { } own ? null : new PairingLink(addresses, own.Port, window.Pin, Identity.FingerprintHex).ToString();
    }

    /// <summary>Pairs with the PC whose QR code was read. An address where another device answers is passed over.</summary>
    public async Task<TrustedPeer> PairWithAsync(PairingLink link, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(link);
        if (string.Equals(link.FingerprintHex, Identity.FingerprintHex, StringComparison.OrdinalIgnoreCase)) throw new PairingFailedException("same-device", 0);
        Exception? last = null;
        foreach (var address in link.Addresses)
        {
            try
            {
                return await PairAsync(address.ToString(), link.Port, link.Pin, new ControlConnectorOptions { Timeout = TimeSpan.FromSeconds(6), ExpectedFingerprint = link.FingerprintHex }, ct).ConfigureAwait(false);
            }
            catch (PairingFailedException ex) when (ex.Reason != "different-device") { throw; }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is PairingFailedException or TransportAuthenticationException or TransportProtocolException
                or SocketException or IOException or OperationCanceledException or TimeoutException or System.Security.Authentication.AuthenticationException)
            {
                last = ex;
            }
        }
        ct.ThrowIfCancellationRequested();
        throw last ?? new PairingFailedException("no-address", 0);
    }
}
