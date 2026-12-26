using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace LanCamera.Transport;

/// <summary>
/// The long-lived identity of this device: an ECDSA P-256 key and a self-signed certificate.
/// The device ID is derived from the public key, so it cannot be claimed without the private key.
/// </summary>
public sealed class DeviceIdentity : IDisposable
{
    internal const string FileName = "device-identity.bin";
    private readonly ECDsa _key;
    private bool _disposed;

    private DeviceIdentity(ECDsa key, X509Certificate2 certificate, string displayName)
    {
        _key = key;
        Certificate = certificate;
        DisplayName = displayName;
        DeviceId = ComputeDeviceId(certificate);
        FingerprintHex = ComputeFingerprintHex(certificate.RawData);
    }

    /// <summary>32 lowercase hex characters: first 16 bytes of SHA-256(SubjectPublicKeyInfo).</summary>
    public string DeviceId { get; }

    /// <summary>Told to the other side when registering.</summary>
    public string DisplayName { get; set; }

    /// <summary>Certificate with private key, usable by SChannel for TLS.</summary>
    public X509Certificate2 Certificate { get; }

    /// <summary>SHA-256 of the certificate DER, lowercase hex.</summary>
    public string FingerprintHex { get; }

    /// <summary>Creates a new in-memory identity (not persisted).</summary>
    public static DeviceIdentity Create(string displayName)
    {
        ArgumentNullException.ThrowIfNull(displayName);
        var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        try
        {
            var request = new CertificateRequest("CN=LanCamera device", key, HashAlgorithmName.SHA256);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
                [new Oid("1.3.6.1.5.5.7.3.1"), new Oid("1.3.6.1.5.5.7.3.2")], false));
            var now = DateTimeOffset.UtcNow;
            using var cert = request.CreateSelfSigned(now.AddDays(-1), now.AddYears(10));
            return new DeviceIdentity(key, ToSchannelUsable(cert.RawData, key), displayName);
        }
        catch
        {
            key.Dispose();
            throw;
        }
    }

    /// <summary>Loads the identity stored in <paramref name="directory"/>, or creates and stores a new one.</summary>
    public static DeviceIdentity LoadOrCreate(string directory, string displayName, ISecretProtector protector)
    {
        ArgumentNullException.ThrowIfNull(directory);
        ArgumentNullException.ThrowIfNull(displayName);
        ArgumentNullException.ThrowIfNull(protector);
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, FileName);
        if (File.Exists(path))
        {
            var plain = protector.Unprotect(File.ReadAllBytes(path));
            try
            {
                return FromStored(plain, displayName);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plain);
            }
        }

        var identity = Create(displayName);
        try
        {
            var plain = identity.ExportStored();
            try
            {
                AtomicFile.Write(path, protector.Protect(plain));
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plain);
            }
            return identity;
        }
        catch
        {
            identity.Dispose();
            throw;
        }
    }

    public byte[] Sign(ReadOnlySpan<byte> data)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _key.SignData(data, HashAlgorithmName.SHA256);
    }

    public static bool Verify(ReadOnlySpan<byte> certificateDer, ReadOnlySpan<byte> data, ReadOnlySpan<byte> signature)
    {
        try
        {
            using var cert = X509CertificateLoader.LoadCertificate(certificateDer);
            using var key = cert.GetECDsaPublicKey();
            return key is not null && key.VerifyData(data, signature, HashAlgorithmName.SHA256);
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    public static string ComputeDeviceId(X509Certificate2 certificate)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        var spki = certificate.PublicKey.ExportSubjectPublicKeyInfo();
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(spki, hash);
        return Convert.ToHexStringLower(hash[..16]);
    }

    internal static string ComputeFingerprintHex(ReadOnlySpan<byte> certificateDer) => Convert.ToHexStringLower(SHA256.HashData(certificateDer));

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        Certificate.Dispose();
        _key.Dispose();
    }

    private byte[] ExportStored()
    {
        var pkcs8 = _key.ExportPkcs8PrivateKey();
        try
        {
            return JsonSerializer.SerializeToUtf8Bytes(new StoredIdentity(1, Certificate.RawData, pkcs8));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pkcs8);
        }
    }

    private static DeviceIdentity FromStored(byte[] plain, string displayName)
    {
        var stored = JsonSerializer.Deserialize<StoredIdentity>(plain)
            ?? throw new CryptographicException("Identity file is empty.");
        if (stored.Version != 1 || stored.Certificate is null || stored.Pkcs8 is null)
        {
            throw new CryptographicException("Unsupported identity file.");
        }
        var key = ECDsa.Create();
        try
        {
            key.ImportPkcs8PrivateKey(stored.Pkcs8, out _);
            CryptographicOperations.ZeroMemory(stored.Pkcs8);
            using var publicCert = X509CertificateLoader.LoadCertificate(stored.Certificate);
            using var certKey = publicCert.GetECDsaPublicKey() ?? throw new CryptographicException("Not an ECDSA certificate.");
            if (!certKey.ExportSubjectPublicKeyInfo().AsSpan().SequenceEqual(key.ExportSubjectPublicKeyInfo()))
            {
                throw new CryptographicException("Identity key does not match certificate.");
            }
            return new DeviceIdentity(key, ToSchannelUsable(stored.Certificate, key), displayName);
        }
        catch
        {
            key.Dispose();
            throw;
        }
    }

    // SChannel cannot use ephemeral CNG keys for TLS; round-trip through an in-memory PKCS#12 so the key is
    // imported into a (per-user, deleted on dispose) key container.
    private static X509Certificate2 ToSchannelUsable(byte[] certificateDer, ECDsa key)
    {
        using var publicCert = X509CertificateLoader.LoadCertificate(certificateDer);
        using var withKey = publicCert.CopyWithPrivateKey(key);
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        var pfx = withKey.Export(X509ContentType.Pkcs12, password);
        try
        {
            return X509CertificateLoader.LoadPkcs12(pfx, password, X509KeyStorageFlags.UserKeySet);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pfx);
        }
    }

    private sealed record StoredIdentity(
        [property: System.Text.Json.Serialization.JsonPropertyName("v")] int Version,
        [property: System.Text.Json.Serialization.JsonPropertyName("cert")] byte[]? Certificate,
        [property: System.Text.Json.Serialization.JsonPropertyName("key")] byte[]? Pkcs8);
}

internal static class AtomicFile
{
    public static void Write(string path, byte[] content)
    {
        var temp = path + ".tmp-" + Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        File.WriteAllBytes(temp, content);
        File.Move(temp, path, overwrite: true);
    }
}
