using LanCamera.Broker.Client;

namespace LanCamera.Broker.Tests;

public sealed class EnvelopeTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 19, 0, 0, 0, TimeSpan.Zero);

    private sealed class Trust(params TestDevice[] devices)
    {
        public bool Verify(string from, ReadOnlySpan<byte> data, ReadOnlySpan<byte> sig)
        {
            var d = devices.FirstOrDefault(x => x.Id == from);
            return d is not null && d.Verify(data, sig);
        }
    }

    private static byte[] Seal(TestDevice from, string to, string rid = "req-1", int ttlSec = 30, byte[]? content = null) =>
        EnvelopeCodec.Seal(from.Id, to, rid, Now.AddSeconds(ttlSec), "application/x-lancamera-offer", content ?? "hello"u8.ToArray(), from.Sign);

    [Fact]
    public void RoundTrip_Ok()
    {
        using var a = new TestDevice();
        using var b = new TestDevice();
        var env = Seal(a, b.Id, content: [1, 2, 3]);
        var r = EnvelopeCodec.Open(env, b.Id, new Trust(a).Verify, new ReplayCache(), Now);
        Assert.True(r.IsValid, r.Reason);
        Assert.Equal(a.Id, r.Envelope!.From);
        Assert.Equal(b.Id, r.Envelope.To);
        Assert.Equal("req-1", r.Envelope.RequestId);
        Assert.Equal(Now.AddSeconds(30), r.Envelope.ExpiresAt);
        Assert.Equal(new byte[] { 1, 2, 3 }, r.Envelope.Content);
    }

    [Fact]
    public void AnySingleByteChange_IsDetected()
    {
        using var a = new TestDevice();
        using var b = new TestDevice();
        var env = Seal(a, b.Id, content: new byte[100]);
        var trust = new Trust(a);
        for (var i = 0; i < env.Length; i++)
        {
            foreach (var mask in new byte[] { 0x01, 0x80 })
            {
                var t = (byte[])env.Clone();
                t[i] ^= mask;
                var r = EnvelopeCodec.Open(t, b.Id, trust.Verify, new ReplayCache(), Now);
                Assert.False(r.IsValid, $"tampering at byte {i} mask {mask:x2} was not detected");
            }
        }
        Assert.False(EnvelopeCodec.Open(env[..^1], b.Id, trust.Verify, new ReplayCache(), Now).IsValid);
        Assert.False(EnvelopeCodec.Open([.. env, 0], b.Id, trust.Verify, new ReplayCache(), Now).IsValid);
        Assert.Equal(EnvelopeStatus.Malformed, EnvelopeCodec.Open([], b.Id, trust.Verify, new ReplayCache(), Now).Status);
    }

    [Fact]
    public async Task TamperingBroker_IsDetectedByReceiver()
    {
        // A sends a sealed envelope through a real broker; the receiver models a malicious broker
        // by flipping one byte of what it relayed. Untouched delivery verifies, tampered fails.
        using var a = new TestDevice();
        using var b = new TestDevice();
        await using var host = await BrokerTestHost.StartAsync(BrokerTestHost.Allow(a, b));
        await using var ca = await host.ConnectAsync(a);
        await using var cb = await host.ConnectAsync(b);
        var inbox = new Inbox(cb);
        var now = DateTimeOffset.UtcNow;
        var rid = Guid.NewGuid().ToString();
        var env = EnvelopeCodec.Seal(a.Id, b.Id, rid, now.AddSeconds(30), "application/sdp", "v=0 ..."u8.ToArray(), a.Sign);
        Assert.True((await ca.SendAsync(b.Id, rid, env, TimeSpan.FromSeconds(30), CancellationToken.None)).Accepted);
        var got = await inbox.NextAsync();

        var tampered = (byte[])got.Payload.Clone();
        tampered[^70] ^= 0x01; // inside signed content/fields region
        var trust = new Trust(a);
        Assert.Equal(EnvelopeStatus.SignatureRejected, EnvelopeCodec.Open(tampered, b.Id, trust.Verify, new ReplayCache(), now).Status);

        var tamperedContent = EnvelopeCodec.Seal(a.Id, b.Id, rid, now.AddSeconds(30), "application/sdp", "v=1 ..."u8.ToArray(), _ => got.Payload[^64..]);
        Assert.Equal(EnvelopeStatus.SignatureRejected, EnvelopeCodec.Open(tamperedContent, b.Id, trust.Verify, new ReplayCache(), now).Status);

        var ok = EnvelopeCodec.Open(got.Payload, b.Id, trust.Verify, new ReplayCache(), now);
        Assert.True(ok.IsValid, ok.Reason);
        Assert.Equal(got.From, ok.Envelope!.From); // broker-reported sender matches signed sender
    }

    [Fact]
    public void WrongRecipient_IsRejected()
    {
        using var a = new TestDevice();
        using var b = new TestDevice();
        using var c = new TestDevice();
        var env = Seal(a, c.Id);
        Assert.Equal(EnvelopeStatus.WrongRecipient, EnvelopeCodec.Open(env, b.Id, new Trust(a).Verify, new ReplayCache(), Now).Status);
    }

    [Fact]
    public void Expired_And_TooFarInFuture_AreRejected()
    {
        using var a = new TestDevice();
        using var b = new TestDevice();
        var trust = new Trust(a);
        var env = Seal(a, b.Id, ttlSec: 30);
        Assert.Equal(EnvelopeStatus.Expired, EnvelopeCodec.Open(env, b.Id, trust.Verify, new ReplayCache(), Now.AddSeconds(30)).Status);
        Assert.Equal(EnvelopeStatus.Expired, EnvelopeCodec.Open(env, b.Id, trust.Verify, new ReplayCache(), Now.AddHours(1)).Status);
        var far = Seal(a, b.Id, ttlSec: 3600);
        Assert.Equal(EnvelopeStatus.TooFarInFuture, EnvelopeCodec.Open(far, b.Id, trust.Verify, new ReplayCache(), Now).Status);
        Assert.True(EnvelopeCodec.Open(far, b.Id, trust.Verify, new ReplayCache(), Now, TimeSpan.FromHours(2)).IsValid);
    }

    [Fact]
    public void Replay_IsRejected_ButOnlyAfterValidSignature()
    {
        using var a = new TestDevice();
        using var b = new TestDevice();
        using var mallory = new TestDevice();
        var trust = new Trust(a);
        var cache = new ReplayCache();

        // forged envelope with A's from and the same request id must not poison the cache
        var forged = EnvelopeCodec.Seal(a.Id, b.Id, "req-1", Now.AddSeconds(30), "x", [1], mallory.Sign);
        Assert.Equal(EnvelopeStatus.SignatureRejected, EnvelopeCodec.Open(forged, b.Id, trust.Verify, cache, Now).Status);
        Assert.Equal(0, cache.Count);

        var env = Seal(a, b.Id, "req-1");
        Assert.True(EnvelopeCodec.Open(env, b.Id, trust.Verify, cache, Now).IsValid);
        Assert.Equal(EnvelopeStatus.Replay, EnvelopeCodec.Open(env, b.Id, trust.Verify, cache, Now.AddSeconds(1)).Status);
        // a different envelope reusing the request id is also a replay
        var env2 = Seal(a, b.Id, "req-1", content: [7]);
        Assert.Equal(EnvelopeStatus.Replay, EnvelopeCodec.Open(env2, b.Id, trust.Verify, cache, Now.AddSeconds(1)).Status);
    }

    [Fact]
    public void UntrustedSender_IsRejected()
    {
        using var a = new TestDevice();
        using var b = new TestDevice();
        using var stranger = new TestDevice();
        // properly self-signed by a device the receiver does not trust
        var env = Seal(stranger, b.Id);
        Assert.Equal(EnvelopeStatus.SignatureRejected, EnvelopeCodec.Open(env, b.Id, new Trust(a).Verify, new ReplayCache(), Now).Status);
        // verifier exceptions are treated as rejection
        Assert.Equal(EnvelopeStatus.SignatureRejected,
            EnvelopeCodec.Open(env, b.Id, (_, _, _) => throw new InvalidOperationException(), new ReplayCache(), Now).Status);
    }

    [Fact]
    public void ReplayCache_IsBounded_FailsClosed_AndExpires()
    {
        var cache = new ReplayCache(capacity: 2);
        Assert.Equal(ReplayCheck.Added, cache.TryAdd("f", "1", Now.AddSeconds(10), Now));
        Assert.Equal(ReplayCheck.Added, cache.TryAdd("f", "2", Now.AddSeconds(20), Now));
        Assert.Equal(ReplayCheck.Full, cache.TryAdd("f", "3", Now.AddSeconds(10), Now));
        Assert.Equal(ReplayCheck.Duplicate, cache.TryAdd("f", "2", Now.AddSeconds(20), Now));
        // first entry expires → room again; the expired id is no longer tracked (its envelope is expired anyway)
        Assert.Equal(ReplayCheck.Added, cache.TryAdd("f", "3", Now.AddSeconds(30), Now.AddSeconds(11)));
        Assert.Equal(2, cache.Count);
    }

    [Fact]
    public void Seal_ValidatesInputs()
    {
        using var a = new TestDevice();
        using var b = new TestDevice();
        Assert.Throws<ArgumentException>(() => EnvelopeCodec.Seal("bad", b.Id, "r", Now, "x", [], a.Sign));
        Assert.Throws<ArgumentException>(() => EnvelopeCodec.Seal(a.Id, b.Id, "r r", Now, "x", [], a.Sign));
        Assert.Throws<ArgumentException>(() => EnvelopeCodec.Seal(a.Id, b.Id, "r", Now, "", [], a.Sign));
        Assert.Throws<ArgumentException>(() => EnvelopeCodec.Seal(a.Id, b.Id, "r", Now, "x", new byte[EnvelopeCodec.MaxContentBytes + 1], a.Sign));
        var max = EnvelopeCodec.Seal(a.Id, b.Id, Guid.NewGuid().ToString(), Now, "application/x-max-length-content-type", new byte[EnvelopeCodec.MaxContentBytes], a.Sign);
        Assert.True(max.Length <= BrokerProtocol.MaxPayloadBytes);
    }

    [Fact]
    public void DerSignatures_AreAccepted()
    {
        using var key = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
        var spki = key.ExportSubjectPublicKeyInfo();
        var data = "abc"u8.ToArray();
        var der = key.SignData(data, System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.DSASignatureFormat.Rfc3279DerSequence);
        Assert.True(BrokerProtocol.VerifyEcdsaP256(spki, data, der));
        Assert.False(BrokerProtocol.VerifyEcdsaP256(spki, "abd"u8, der));
        Assert.False(BrokerProtocol.VerifyEcdsaP256([1, 2, 3], data, der));
    }
}
