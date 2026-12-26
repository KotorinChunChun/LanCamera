using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LanCamera.Transport;

[Flags]
public enum PeerPermissions
{
    None = 0,
    ViewStreams = 1,
    SendStreams = 2,
    Ptz = 4,
    All = 7,
}

/// <summary>A device that completed pairing. <see cref="Permissions"/> are what this device grants to the peer.</summary>
/// <remarks><see cref="CertificateDer"/> is the peer's TLS certificate captured at pairing time (verifies signatures before any TLS session exists).</remarks>
public sealed record TrustedPeer(string DeviceId, string DisplayName, string FingerprintHex, PeerPermissions Permissions, DateTimeOffset PairedAt, byte[]? CertificateDer = null);

/// <summary>
/// Paired devices. Thread-safe. When created by <see cref="Load"/>, every change is persisted immediately
/// (encrypted and integrity-protected by the <see cref="ISecretProtector"/>).
/// </summary>
public sealed class TrustStore
{
    private readonly object _gate = new();
    private readonly Dictionary<string, TrustedPeer> _peers = new(StringComparer.Ordinal);
    private readonly string? _path;
    private readonly ISecretProtector? _protector;

    /// <summary>Creates an in-memory store that is never persisted.</summary>
    public TrustStore()
    {
    }

    private TrustStore(string path, ISecretProtector protector)
    {
        _path = path;
        _protector = protector;
    }

    /// <summary>Raised after a peer was removed. Connections to that peer close immediately.</summary>
    public event Action<TrustedPeer>? PeerRevoked;

    /// <summary>Raised after a peer was added or updated.</summary>
    public event Action<TrustedPeer>? PeerChanged;

    public IReadOnlyList<TrustedPeer> Peers
    {
        get
        {
            lock (_gate)
            {
                return [.. _peers.Values.OrderBy(p => p.PairedAt)];
            }
        }
    }

    /// <summary>Loads the store from <paramref name="path"/> (empty if the file does not exist). Throws if the file was tampered with.</summary>
    public static TrustStore Load(string path, ISecretProtector protector)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(protector);
        var store = new TrustStore(Path.GetFullPath(path), protector);
        if (File.Exists(path))
        {
            var plain = protector.Unprotect(File.ReadAllBytes(path));
            var file = JsonSerializer.Deserialize<StoredFile>(plain) ?? throw new CryptographicException("Trust store is empty.");
            if (file.Version != 1 || file.Peers is null)
            {
                throw new CryptographicException("Unsupported trust store file.");
            }
            foreach (var peer in file.Peers)
            {
                if (!IsValidDeviceId(peer.DeviceId) || peer.FingerprintHex is not { Length: 64 }
                    || (peer.CertificateDer is not null && !CertificateMatches(peer)))
                {
                    throw new CryptographicException("Trust store contains an invalid entry.");
                }
                store._peers[peer.DeviceId] = peer;
            }
        }
        return store;
    }

    public bool TryGet(string deviceId, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out TrustedPeer? peer)
    {
        ArgumentNullException.ThrowIfNull(deviceId);
        lock (_gate)
        {
            return _peers.TryGetValue(deviceId, out peer);
        }
    }

    public bool Contains(string deviceId) => TryGet(deviceId, out _);

    /// <summary>A delayed hello may rename a current peer, never recreate it or restore old permissions.</summary>
    public void UpdateDisplayName(string deviceId, string name)
    {
        TrustedPeer updated;
        lock (_gate)
        {
            if (!_peers.TryGetValue(deviceId, out var current) || current.DisplayName == name) return;
            updated = current with { DisplayName = name };
            _peers[deviceId] = updated;
            try { SaveLocked(); }
            catch { _peers[deviceId] = current; throw; }
        }
        PeerChanged?.Invoke(updated);
    }

    public void AddOrUpdate(TrustedPeer peer)
    {
        ArgumentNullException.ThrowIfNull(peer);
        if (!IsValidDeviceId(peer.DeviceId))
        {
            throw new ArgumentException("Invalid device ID.", nameof(peer));
        }
        if (peer.FingerprintHex is not { Length: 64 })
        {
            throw new ArgumentException("Invalid fingerprint.", nameof(peer));
        }
        if (peer.CertificateDer is not null && !CertificateMatches(peer))
        {
            throw new ArgumentException("The certificate does not match the device ID and fingerprint.", nameof(peer));
        }
        TrustedPeer? replaced;
        lock (_gate)
        {
            _peers.TryGetValue(peer.DeviceId, out replaced);
            _peers[peer.DeviceId] = peer;
            SaveLocked();
        }
        // A different certificate for the same device ID invalidates live sessions bound to the old one.
        if (replaced is not null && !string.Equals(replaced.FingerprintHex, peer.FingerprintHex, StringComparison.Ordinal))
        {
            PeerRevoked?.Invoke(replaced);
        }
        PeerChanged?.Invoke(peer);
    }

    /// <summary>Removes the peer and raises <see cref="PeerRevoked"/>. Returns false if it was not present.</summary>
    public bool Remove(string deviceId)
    {
        ArgumentNullException.ThrowIfNull(deviceId);
        TrustedPeer? removed;
        lock (_gate)
        {
            if (!_peers.Remove(deviceId, out removed))
            {
                return false;
            }
            try { SaveLocked(); }
            catch
            {
                // Keep the entry visible so the user can retry a failed removal.
                _peers[deviceId] = removed;
                throw;
            }
        }
        PeerRevoked?.Invoke(removed);
        return true;
    }

    /// <summary>Writes the store to disk (no-op for in-memory stores). Changes are saved automatically.</summary>
    public void Save()
    {
        lock (_gate)
        {
            SaveLocked();
        }
    }

    private static bool CertificateMatches(TrustedPeer peer)
    {
        try
        {
            using var cert = System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadCertificate(peer.CertificateDer!);
            return string.Equals(DeviceIdentity.ComputeFingerprintHex(peer.CertificateDer), peer.FingerprintHex, StringComparison.Ordinal)
                && string.Equals(DeviceIdentity.ComputeDeviceId(cert), peer.DeviceId, StringComparison.Ordinal);
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    internal static bool IsValidDeviceId(string? id) =>
        id is { Length: 32 } && id.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

    private void SaveLocked()
    {
        if (_path is null || _protector is null)
        {
            return;
        }
        var plain = JsonSerializer.SerializeToUtf8Bytes(new StoredFile(1, [.. _peers.Values]));
        try
        {
            var directory = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }
            AtomicFile.Write(_path, _protector.Protect(plain));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    private sealed record StoredFile(
        [property: JsonPropertyName("v")] int Version,
        [property: JsonPropertyName("peers")] List<TrustedPeer>? Peers);
}
