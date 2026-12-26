using System.Security.Cryptography;

namespace LanCamera.Transport.Tests;

public sealed class IdentityAndStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "lancamera-transport-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    [Fact]
    public void Device_id_is_derived_from_the_public_key()
    {
        using var a = DeviceIdentity.Create("A");
        using var b = DeviceIdentity.Create("A");
        Assert.Matches("^[0-9a-f]{32}$", a.DeviceId);
        Assert.NotEqual(a.DeviceId, b.DeviceId);
        Assert.Equal(a.DeviceId, DeviceIdentity.ComputeDeviceId(a.Certificate));
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(a.Certificate.PublicKey.ExportSubjectPublicKeyInfo()))[..32], a.DeviceId);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(a.Certificate.RawData)), a.FingerprintHex);
        Assert.True(a.Certificate.HasPrivateKey);
        Assert.Equal("CN=LanCamera device", a.Certificate.Subject);
        Assert.True(a.Certificate.NotAfter > DateTime.Now.AddYears(9));

        var signature = a.Sign("data"u8);
        Assert.True(DeviceIdentity.Verify(a.Certificate.RawData, "data"u8, signature));
        Assert.False(DeviceIdentity.Verify(b.Certificate.RawData, "data"u8, signature));
        Assert.False(DeviceIdentity.Verify(a.Certificate.RawData, "date"u8, signature));
        Assert.False(DeviceIdentity.Verify([1, 2, 3], "data"u8, signature));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Identity_persists_with_protection_and_detects_tampering(bool dpapi)
    {
        ISecretProtector protector = dpapi ? new DpapiSecretProtector("transport-tests") : new EphemeralSecretProtector();
        string id;
        using (var first = DeviceIdentity.LoadOrCreate(_dir, "Camera", protector))
        {
            id = first.DeviceId;
        }
        var path = Path.Combine(_dir, DeviceIdentity.FileName);
        var bytes = await File.ReadAllBytesAsync(path);
        Assert.DoesNotContain("PRIVATE"u8.ToArray(), Chunks(bytes));
        using (var second = DeviceIdentity.LoadOrCreate(_dir, "Renamed", protector))
        {
            Assert.Equal(id, second.DeviceId);
            Assert.Equal("Renamed", second.DisplayName);
            Assert.True(DeviceIdentity.Verify(second.Certificate.RawData, "x"u8, second.Sign("x"u8)));
            // The reloaded identity still works for TLS.
            var trust = new TrustStore();
            await using var listener = new ControlListener(second, trust, new ControlListenerOptions { LoopbackOnly = true });
            listener.Start();
            using var viewer = DeviceIdentity.Create("Viewer");
            var window = listener.Pairing.Open(TimeSpan.FromSeconds(10));
            await ControlConnector.PairAsync(listener.LocalEndPoint, viewer, new TrustStore(), window.Pin, PeerPermissions.All, TestUtil.Token);
        }

        bytes[bytes.Length / 2] ^= 0x01;
        await File.WriteAllBytesAsync(path, bytes);
        Assert.ThrowsAny<CryptographicException>(() => DeviceIdentity.LoadOrCreate(_dir, "Camera", protector));

        if (dpapi)
        {
            // A different purpose (entropy) cannot read it either.
            using (DeviceIdentity.LoadOrCreate(Path.Combine(_dir, "other"), "x", protector))
            {
            }
            Assert.ThrowsAny<CryptographicException>(() =>
                DeviceIdentity.LoadOrCreate(Path.Combine(_dir, "other"), "x", new DpapiSecretProtector("another-purpose")));
        }
    }

    [Fact]
    public void Trust_store_persists_with_dpapi_detects_tampering_and_raises_revocation()
    {
        var protector = new DpapiSecretProtector("transport-tests");
        var path = Path.Combine(_dir, "trust.bin");
        using var peerIdentity = DeviceIdentity.Create("Peer");
        var store = TrustStore.Load(path, protector);
        Assert.Empty(store.Peers);
        var peer = new TrustedPeer(peerIdentity.DeviceId, "Peer", peerIdentity.FingerprintHex, PeerPermissions.ViewStreams | PeerPermissions.Ptz,
            DateTimeOffset.UtcNow, peerIdentity.Certificate.RawData);
        store.AddOrUpdate(peer);
        store.AddOrUpdate(new TrustedPeer(new string('a', 32), "Other", new string('b', 64), PeerPermissions.None, DateTimeOffset.UtcNow));
        Assert.DoesNotContain("Peer"u8.ToArray(), Chunks(File.ReadAllBytes(path)));

        var reloaded = TrustStore.Load(path, protector);
        Assert.Equal(2, reloaded.Peers.Count);
        Assert.True(reloaded.TryGet(peer.DeviceId, out var loaded));
        Assert.Equal(peer.FingerprintHex, loaded.FingerprintHex);
        Assert.Equal(peer.Permissions, loaded.Permissions);
        Assert.Equal(peer.CertificateDer, loaded.CertificateDer);

        reloaded.UpdateDisplayName(peer.DeviceId, "Renamed");
        Assert.True(reloaded.TryGet(peer.DeviceId, out var renamed));
        Assert.Equal("Renamed", renamed.DisplayName);
        Assert.Equal(loaded.Permissions, renamed.Permissions);
        TrustedPeer? revoked = null;
        reloaded.PeerRevoked += p => revoked = p;
        Assert.True(reloaded.Remove(peer.DeviceId));
        Assert.Equal(peer.DeviceId, revoked!.DeviceId);
        reloaded.UpdateDisplayName(peer.DeviceId, "Late hello");
        Assert.False(reloaded.Remove(peer.DeviceId));
        Assert.Single(TrustStore.Load(path, protector).Peers);

        var bytes = File.ReadAllBytes(path);
        bytes[^5] ^= 0x10;
        File.WriteAllBytes(path, bytes);
        Assert.ThrowsAny<CryptographicException>(() => TrustStore.Load(path, protector));
    }

    [Fact]
    public void Trust_store_rejects_inconsistent_entries_and_certificate_swap_revokes()
    {
        using var a = DeviceIdentity.Create("A");
        using var b = DeviceIdentity.Create("B");
        var store = new TrustStore();
        Assert.Throws<ArgumentException>(() => store.AddOrUpdate(new TrustedPeer("XYZ", "x", a.FingerprintHex, PeerPermissions.All, DateTimeOffset.UtcNow)));
        Assert.Throws<ArgumentException>(() => store.AddOrUpdate(new TrustedPeer(a.DeviceId, "x", a.FingerprintHex, PeerPermissions.All, DateTimeOffset.UtcNow, b.Certificate.RawData)));
        store.AddOrUpdate(new TrustedPeer(a.DeviceId, "A", a.FingerprintHex, PeerPermissions.All, DateTimeOffset.UtcNow));
        var revoked = 0;
        store.PeerRevoked += _ => revoked++;
        store.AddOrUpdate(new TrustedPeer(a.DeviceId, "A2", a.FingerprintHex, PeerPermissions.ViewStreams, DateTimeOffset.UtcNow));
        Assert.Equal(0, revoked);
        store.AddOrUpdate(new TrustedPeer(a.DeviceId, "A", new string('c', 64), PeerPermissions.All, DateTimeOffset.UtcNow));
        Assert.Equal(1, revoked);
    }

    [Fact]
    public void Ephemeral_protector_round_trips_and_detects_tampering()
    {
        var p = new EphemeralSecretProtector();
        var data = p.Protect("secret"u8);
        Assert.Equal("secret"u8.ToArray(), p.Unprotect(data));
        data[^1] ^= 1;
        Assert.ThrowsAny<CryptographicException>(() => p.Unprotect(data));
        Assert.ThrowsAny<CryptographicException>(() => new EphemeralSecretProtector().Unprotect(p.Protect("x"u8)));
    }

    private static IEnumerable<byte[]> Chunks(byte[] bytes) => [bytes];
}
