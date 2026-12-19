using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;

namespace LanCamera.Transport;

/// <summary>TLS 1.3 setup shared by both sides. Peers use self-signed certificates that are pinned at pairing time.</summary>
internal static class Tls
{
    // Chain building is meaningless for self-signed device certificates; identity is checked against the trust store
    // (or bound to the PIN during pairing) right after the handshake.
    private static bool AcceptAnyPresentedCertificate(object sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors) =>
        certificate is not null;

    public static SslServerAuthenticationOptions ServerOptions(SslStreamCertificateContext context) => new()
    {
        ServerCertificateContext = context,
        ClientCertificateRequired = true,
        EnabledSslProtocols = SslProtocols.Tls13,
        CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
        RemoteCertificateValidationCallback = AcceptAnyPresentedCertificate,
        AllowRenegotiation = false,
    };

    public static SslClientAuthenticationOptions ClientOptions(SslStreamCertificateContext context) => new()
    {
        TargetHost = "lancamera",
        ClientCertificateContext = context,
        EnabledSslProtocols = SslProtocols.Tls13,
        CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
        RemoteCertificateValidationCallback = AcceptAnyPresentedCertificate,
        AllowRenegotiation = false,
    };

    public static SslStreamCertificateContext CreateContext(DeviceIdentity identity) =>
        SslStreamCertificateContext.Create(identity.Certificate, additionalCertificates: null, offline: true);

    public static (X509Certificate2 Certificate, string DeviceId, string Fingerprint) RemoteIdentity(SslStream stream)
    {
        if (stream.RemoteCertificate is not { } remote)
        {
            throw new TransportAuthenticationException("The peer did not present a certificate.");
        }
        var cert = remote as X509Certificate2 ?? X509CertificateLoader.LoadCertificate(remote.GetRawCertData());
        return (cert, DeviceIdentity.ComputeDeviceId(cert), DeviceIdentity.ComputeFingerprintHex(cert.RawData));
    }

    public static async Task<(TcpClient Client, SslStream Stream)> ConnectAsync(IPEndPoint endPoint, SslStreamCertificateContext context, CancellationToken cancellationToken)
    {
        var client = new TcpClient(endPoint.AddressFamily) { NoDelay = true };
        try
        {
            await client.ConnectAsync(endPoint, cancellationToken).ConfigureAwait(false);
            var ssl = new SslStream(client.GetStream(), leaveInnerStreamOpen: false);
            try
            {
                await ssl.AuthenticateAsClientAsync(ClientOptions(context), cancellationToken).ConfigureAwait(false);
                return (client, ssl);
            }
            catch
            {
                await ssl.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }
}
