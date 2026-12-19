using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace LanCamera.Remote;

/// <summary>Self-signed ECDSA P-256 server certificate, persisted with DPAPI and reused across restarts.</summary>
internal static class ServerCertificate
{
    internal const string FileName = "remote-server-cert.bin";
    private const string Purpose = "Remote.ServerCert.v1";

    // iOS rejects TLS server certificates valid for more than 825 days; stay well below.
    private static readonly TimeSpan Validity = TimeSpan.FromDays(397);
    private static readonly TimeSpan RenewBefore = TimeSpan.FromDays(30);

    public static X509Certificate2 LoadOrCreate(string dataDirectory, IPAddress bindAddress, Action<string>? log)
    {
        var path = Path.Combine(dataDirectory, FileName);
        if (File.Exists(path))
        {
            try
            {
                var pfx = Dpapi.Unprotect(File.ReadAllBytes(path), Purpose);
                var cert = X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.UserKeySet);
                CryptographicOperations.ZeroMemory(pfx);
                if (IsUsable(cert, bindAddress)) return cert;
                log?.Invoke("server certificate expired or does not cover the bind address; regenerating");
                cert.Dispose();
            }
            catch (CryptographicException)
            {
                log?.Invoke("server certificate could not be read; regenerating");
            }
        }
        return Create(path, bindAddress);
    }

    private static bool IsUsable(X509Certificate2 cert, IPAddress bindAddress)
    {
        if (!cert.HasPrivateKey) return false;
        var now = DateTime.Now;
        if (cert.NotBefore > now || cert.NotAfter - RenewBefore < now) return false;
        if (IsWildcard(bindAddress)) return true;
        foreach (var ext in cert.Extensions)
        {
            if (ext is X509SubjectAlternativeNameExtension san)
                return san.EnumerateIPAddresses().Any(a => a.Equals(bindAddress));
        }
        return false;
    }

    internal static bool IsWildcard(IPAddress a) => a.Equals(IPAddress.Any) || a.Equals(IPAddress.IPv6Any);

    private static X509Certificate2 Create(string path, IPAddress bindAddress)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest("CN=LanCamera Remote " + Environment.MachineName, key, HashAlgorithmName.SHA256);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        san.AddDnsName(Environment.MachineName);
        san.AddIpAddress(IPAddress.Loopback);
        san.AddIpAddress(IPAddress.IPv6Loopback);
        if (!IsWildcard(bindAddress) && !IPAddress.IsLoopback(bindAddress)) san.AddIpAddress(bindAddress);
        req.CertificateExtensions.Add(san.Build());
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, false));
        var notBefore = DateTimeOffset.UtcNow.AddMinutes(-5);
        using var generated = req.CreateSelfSigned(notBefore, notBefore + Validity);
        var pfx = generated.Export(X509ContentType.Pkcs12);
        try
        {
            Dpapi.WriteFile(path, pfx, Purpose);
            // Re-import so SChannel gets a usable (non-ephemeral) private key.
            return X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.UserKeySet);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pfx);
        }
    }

    public static string Fingerprint(X509Certificate2 cert) => cert.GetCertHashString(HashAlgorithmName.SHA256);
}
