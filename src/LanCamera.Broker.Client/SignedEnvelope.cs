using System.Buffers.Binary;
using System.Text;

namespace LanCamera.Broker.Client;

/// <summary>
/// End-to-end signed message carried as an opaque broker payload. The broker cannot alter
/// sender, recipient, request id, expiry or content without the receiver detecting it.
/// </summary>
public sealed record SignedEnvelope(
    string From,
    string To,
    string RequestId,
    DateTimeOffset ExpiresAt,
    string ContentType,
    byte[] Content,
    byte[] Signature);

public enum EnvelopeStatus
{
    Ok = 0,
    Malformed,
    WrongRecipient,
    Expired,
    TooFarInFuture,
    SignatureRejected,
    Replay,
    ReplayCacheFull,
}

public sealed record EnvelopeVerificationResult(EnvelopeStatus Status, SignedEnvelope? Envelope)
{
    public bool IsValid => Status == EnvelopeStatus.Ok && Envelope is not null;

    /// <summary>Stable reason code for logs/UI (contains no message content).</summary>
    public string Reason => Status switch
    {
        EnvelopeStatus.Ok => "ok",
        EnvelopeStatus.Malformed => "malformed",
        EnvelopeStatus.WrongRecipient => "wrong_recipient",
        EnvelopeStatus.Expired => "expired",
        EnvelopeStatus.TooFarInFuture => "too_far_in_future",
        EnvelopeStatus.SignatureRejected => "signature_rejected",
        EnvelopeStatus.Replay => "replay",
        EnvelopeStatus.ReplayCacheFull => "replay_cache_full",
        _ => "unknown",
    };

    internal static EnvelopeVerificationResult Fail(EnvelopeStatus s) => new(s, null);
}

/// <summary>
/// Binary envelope codec.
/// Layout (big endian): "LCE1" | u16 len from | u16 len to | u16 len requestId | i64 expiresAt(unix ms)
/// | u16 len contentType | u32 len content | u16 len signature.
/// The signature covers every byte before the signature length prefix.
/// </summary>
public static class EnvelopeCodec
{
    private static ReadOnlySpan<byte> Magic => "LCE1"u8;
    public const int MaxContentTypeLength = 64;

    /// <summary>Maximum content size so that a sealed envelope fits the broker payload limit.</summary>
    public const int MaxContentBytes = BrokerProtocol.MaxPayloadBytes - 512;

    /// <summary>Default upper bound on how far in the future an envelope may expire.</summary>
    public static readonly TimeSpan DefaultMaxLifetime = TimeSpan.FromSeconds(BrokerProtocol.MaxTtlSeconds * 2);

    public static byte[] Seal(string from, string to, string requestId, DateTimeOffset expiresAt,
        string contentType, ReadOnlySpan<byte> content, Func<ReadOnlySpan<byte>, byte[]> sign)
    {
        ArgumentNullException.ThrowIfNull(sign);
        if (!BrokerProtocol.IsValidDeviceId(from)) throw new ArgumentException("invalid device id", nameof(from));
        if (!BrokerProtocol.IsValidDeviceId(to)) throw new ArgumentException("invalid device id", nameof(to));
        if (!BrokerProtocol.IsValidRequestId(requestId)) throw new ArgumentException("invalid request id", nameof(requestId));
        if (!IsValidContentType(contentType)) throw new ArgumentException("invalid content type", nameof(contentType));
        if (content.Length > MaxContentBytes) throw new ArgumentException("content too large", nameof(content));

        var body = new List<byte>(content.Length + 256);
        body.AddRange(Magic.ToArray());
        AddU16String(body, from);
        AddU16String(body, to);
        AddU16String(body, requestId);
        Span<byte> tmp = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(tmp, expiresAt.ToUnixTimeMilliseconds());
        body.AddRange(tmp.ToArray());
        AddU16String(body, contentType);
        BinaryPrimitives.WriteUInt32BigEndian(tmp, (uint)content.Length);
        body.AddRange(tmp[..4].ToArray());
        body.AddRange(content.ToArray());

        var signed = body.ToArray();
        var sig = sign(signed) ?? throw new InvalidOperationException("sign returned null");
        if (sig.Length == 0 || sig.Length > BrokerProtocol.MaxSignatureBytes)
        {
            throw new InvalidOperationException("signature length out of range");
        }
        var result = new byte[signed.Length + 2 + sig.Length];
        signed.CopyTo(result, 0);
        BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(signed.Length), (ushort)sig.Length);
        sig.CopyTo(result, signed.Length + 2);
        return result;
    }

    /// <summary>
    /// Parses and verifies an envelope. Checks, in order: structure, recipient, expiry window,
    /// signature (via <paramref name="verify"/>, which must return false for unknown/untrusted senders),
    /// then replay. A replayed request id is only recorded after the signature is valid.
    /// </summary>
    public static EnvelopeVerificationResult Open(byte[] payload, string selfDeviceId,
        Func<string, ReadOnlySpan<byte>, ReadOnlySpan<byte>, bool> verify, ReplayCache cache,
        DateTimeOffset now, TimeSpan? maxLifetime = null)
    {
        ArgumentNullException.ThrowIfNull(verify);
        ArgumentNullException.ThrowIfNull(cache);
        if (payload is null || payload.Length > BrokerProtocol.MaxPayloadBytes)
        {
            return EnvelopeVerificationResult.Fail(EnvelopeStatus.Malformed);
        }
        if (!TryParse(payload, out var env, out var signedLength))
        {
            return EnvelopeVerificationResult.Fail(EnvelopeStatus.Malformed);
        }
        if (!string.Equals(env.To, selfDeviceId, StringComparison.Ordinal))
        {
            return EnvelopeVerificationResult.Fail(EnvelopeStatus.WrongRecipient);
        }
        if (env.ExpiresAt <= now)
        {
            return EnvelopeVerificationResult.Fail(EnvelopeStatus.Expired);
        }
        if (env.ExpiresAt - now > (maxLifetime ?? DefaultMaxLifetime))
        {
            return EnvelopeVerificationResult.Fail(EnvelopeStatus.TooFarInFuture);
        }
        bool ok;
        try
        {
            ok = verify(env.From, payload.AsSpan(0, signedLength), env.Signature);
        }
        catch (Exception)
        {
            ok = false;
        }
        if (!ok)
        {
            return EnvelopeVerificationResult.Fail(EnvelopeStatus.SignatureRejected);
        }
        return cache.TryAdd(env.From, env.RequestId, env.ExpiresAt, now) switch
        {
            ReplayCheck.Added => new EnvelopeVerificationResult(EnvelopeStatus.Ok, env),
            ReplayCheck.Duplicate => EnvelopeVerificationResult.Fail(EnvelopeStatus.Replay),
            _ => EnvelopeVerificationResult.Fail(EnvelopeStatus.ReplayCacheFull),
        };
    }

    private static bool TryParse(byte[] data, out SignedEnvelope env, out int signedLength)
    {
        env = null!;
        signedLength = 0;
        var r = new Reader(data);
        if (!r.TryBytes(4, out var magic) || !magic.SequenceEqual(Magic)) return false;
        if (!r.TryU16String(out var from) || !BrokerProtocol.IsValidDeviceId(from)) return false;
        if (!r.TryU16String(out var to) || !BrokerProtocol.IsValidDeviceId(to)) return false;
        if (!r.TryU16String(out var requestId) || !BrokerProtocol.IsValidRequestId(requestId)) return false;
        if (!r.TryBytes(8, out var exp)) return false;
        var expMs = BinaryPrimitives.ReadInt64BigEndian(exp);
        if (expMs < 0 || expMs > 253402300799999) return false;
        if (!r.TryU16String(out var contentType) || !IsValidContentType(contentType)) return false;
        if (!r.TryBytes(4, out var lenBytes)) return false;
        var contentLen = BinaryPrimitives.ReadUInt32BigEndian(lenBytes);
        if (contentLen > MaxContentBytes) return false;
        if (!r.TryBytes((int)contentLen, out var content)) return false;
        signedLength = r.Position;
        if (!r.TryBytes(2, out var sigLenBytes)) return false;
        var sigLen = BinaryPrimitives.ReadUInt16BigEndian(sigLenBytes);
        if (sigLen == 0 || sigLen > BrokerProtocol.MaxSignatureBytes) return false;
        if (!r.TryBytes(sigLen, out var sig)) return false;
        if (r.Position != data.Length) return false; // no trailing bytes
        env = new SignedEnvelope(from, to, requestId, DateTimeOffset.FromUnixTimeMilliseconds(expMs),
            contentType, content.ToArray(), sig.ToArray());
        return true;
    }

    private static bool IsValidContentType(string? s)
    {
        if (string.IsNullOrEmpty(s) || s.Length > MaxContentTypeLength) return false;
        foreach (var c in s)
        {
            if (c is < '!' or > '~') return false;
        }
        return true;
    }

    private static void AddU16String(List<byte> body, string s)
    {
        var b = Encoding.UTF8.GetBytes(s);
        body.Add((byte)(b.Length >> 8));
        body.Add((byte)b.Length);
        body.AddRange(b);
    }

    private ref struct Reader
    {
        private readonly ReadOnlySpan<byte> _data;
        public int Position { get; private set; }

        public Reader(ReadOnlySpan<byte> data)
        {
            _data = data;
            Position = 0;
        }

        public bool TryBytes(int count, out ReadOnlySpan<byte> bytes)
        {
            if (count < 0 || _data.Length - Position < count)
            {
                bytes = default;
                return false;
            }
            bytes = _data.Slice(Position, count);
            Position += count;
            return true;
        }

        public bool TryU16String(out string value)
        {
            value = string.Empty;
            if (!TryBytes(2, out var len)) return false;
            var n = BinaryPrimitives.ReadUInt16BigEndian(len);
            if (n > 256 || !TryBytes(n, out var b)) return false;
            value = Encoding.UTF8.GetString(b);
            return true;
        }
    }
}

public enum ReplayCheck
{
    Added,
    Duplicate,
    Full,
}

/// <summary>
/// Bounded, time-limited set of (from, requestId) pairs. Entries are kept until their expiry;
/// when full of live entries new ones are refused (fail closed) instead of evicting live ones.
/// </summary>
public sealed class ReplayCache
{
    private readonly int _capacity;
    private readonly Dictionary<(string From, string RequestId), DateTimeOffset> _entries = [];
    private readonly PriorityQueue<(string From, string RequestId), DateTimeOffset> _byExpiry = new();
    private readonly Lock _gate = new();

    public ReplayCache(int capacity = 4096)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        _capacity = capacity;
    }

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _entries.Count;
            }
        }
    }

    public ReplayCheck TryAdd(string from, string requestId, DateTimeOffset expiresAt, DateTimeOffset now)
    {
        lock (_gate)
        {
            Purge(now);
            var key = (from, requestId);
            if (_entries.ContainsKey(key))
            {
                return ReplayCheck.Duplicate;
            }
            if (_entries.Count >= _capacity)
            {
                return ReplayCheck.Full;
            }
            _entries[key] = expiresAt;
            _byExpiry.Enqueue(key, expiresAt);
            return ReplayCheck.Added;
        }
    }

    private void Purge(DateTimeOffset now)
    {
        while (_byExpiry.TryPeek(out var key, out var exp) && exp <= now)
        {
            _byExpiry.Dequeue();
            if (_entries.TryGetValue(key, out var current) && current == exp)
            {
                _entries.Remove(key);
            }
        }
    }
}
