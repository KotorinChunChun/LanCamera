using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace LanCamera.Broker.Client;

/// <summary>
/// Wire constants and helpers shared by the broker server and its client.
/// The broker only relays opaque payloads between registered devices; identity and
/// authorization of the peer are decided end-to-end by the devices themselves.
/// </summary>
public static class BrokerProtocol
{
    public const string ConnectPath = "/v1/connect";
    public const string HealthPath = "/healthz";
    public const string HelloContext = "lancamera-broker-v1";

    /// <summary>Maximum size of a single WebSocket text message (bytes, UTF-8).</summary>
    public const int MaxMessageBytes = 16 * 1024;

    /// <summary>Maximum decoded payload size of a <c>send</c>/<c>deliver</c> message.</summary>
    public const int MaxPayloadBytes = 8 * 1024;

    public const int NonceBytes = 32;
    public const int MinTtlSeconds = 1;
    public const int MaxTtlSeconds = 60;
    public const int MaxRequestIdLength = 64;
    public const int MaxPublicKeyBytes = 512;
    public const int MaxSignatureBytes = 160;

    /// <summary>Device id = lowercase hex of the first 16 bytes of SHA-256(SubjectPublicKeyInfo).</summary>
    public static string ComputeDeviceId(ReadOnlySpan<byte> publicKeySpki)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(publicKeySpki, hash);
        return Convert.ToHexStringLower(hash[..16]);
    }

    /// <summary>True if <paramref name="deviceId"/> is exactly 32 lowercase hex characters.</summary>
    public static bool IsValidDeviceId(string? deviceId)
    {
        if (deviceId is null || deviceId.Length != 32)
        {
            return false;
        }
        foreach (var c in deviceId)
        {
            if (!(c is >= '0' and <= '9' || c is >= 'a' and <= 'f'))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>Request ids: 1..64 chars of [A-Za-z0-9-_]. A UUID is recommended.</summary>
    public static bool IsValidRequestId(string? requestId)
    {
        if (string.IsNullOrEmpty(requestId) || requestId.Length > MaxRequestIdLength)
        {
            return false;
        }
        foreach (var c in requestId)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c == '-' || c == '_'))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>Bytes signed by the client in <c>hello</c>: nonce || UTF8(deviceId) || UTF8("lancamera-broker-v1").</summary>
    public static byte[] BuildHelloSigningInput(ReadOnlySpan<byte> nonce, string deviceId)
    {
        ArgumentNullException.ThrowIfNull(deviceId);
        var id = Encoding.UTF8.GetBytes(deviceId);
        var ctx = Encoding.UTF8.GetBytes(HelloContext);
        var buf = new byte[nonce.Length + id.Length + ctx.Length];
        nonce.CopyTo(buf);
        id.CopyTo(buf.AsSpan(nonce.Length));
        ctx.CopyTo(buf.AsSpan(nonce.Length + id.Length));
        return buf;
    }

    /// <summary>
    /// Verifies an ECDSA P-256/SHA-256 signature against a SubjectPublicKeyInfo.
    /// Accepts IEEE P1363 (64 byte r||s) or DER (RFC 3279) encoding.
    /// Returns false on any malformed input; never throws for bad data.
    /// </summary>
    public static bool VerifyEcdsaP256(ReadOnlySpan<byte> publicKeySpki, ReadOnlySpan<byte> data, ReadOnlySpan<byte> signature)
    {
        if (publicKeySpki.IsEmpty || publicKeySpki.Length > MaxPublicKeyBytes || signature.IsEmpty || signature.Length > MaxSignatureBytes)
        {
            return false;
        }
        try
        {
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportSubjectPublicKeyInfo(publicKeySpki, out var read);
            if (read != publicKeySpki.Length || ecdsa.KeySize != 256)
            {
                return false;
            }
            var p = ecdsa.ExportParameters(false);
            if (p.Curve.Oid?.Value != ECCurve.NamedCurves.nistP256.Oid.Value)
            {
                return false;
            }
            var format = signature.Length == 64 ? DSASignatureFormat.IeeeP1363FixedFieldConcatenation : DSASignatureFormat.Rfc3279DerSequence;
            return ecdsa.VerifyData(data, signature, HashAlgorithmName.SHA256, format);
        }
        catch (CryptographicException)
        {
            return false;
        }
    }
}

/// <summary>Message type names (<c>type</c> field).</summary>
public static class BrokerMessageTypes
{
    // server -> client
    public const string Challenge = "challenge";
    public const string Welcome = "welcome";
    public const string Ack = "ack";
    public const string Error = "error";
    public const string Deliver = "deliver";
    public const string Expired = "expired";
    // client -> server
    public const string Hello = "hello";
    public const string Send = "send";
}

/// <summary>Reason codes carried in <c>error.code</c>, <c>ack.status</c> and close descriptions.</summary>
public static class BrokerReasons
{
    // ack.status
    public const string Delivered = "delivered";
    public const string Queued = "queued";

    // send errors (connection stays open)
    public const string BadRequest = "bad_request";
    public const string InvalidRecipient = "invalid_recipient";
    public const string SelfRecipient = "self_recipient";
    public const string RecipientNotAllowed = "recipient_not_allowed";
    public const string DuplicateRequest = "duplicate_request";
    public const string PayloadTooLarge = "payload_too_large";
    public const string InvalidTtl = "invalid_ttl";
    public const string RateLimited = "rate_limited";
    public const string QueueFull = "queue_full";
    public const string ServerBusy = "server_busy";
    public const string RecipientRevoked = "recipient_revoked";

    // close reasons (connection is closed)
    public const string ProtocolError = "protocol_error";
    public const string MessageTooBig = "message_too_big";
    public const string AuthTimeout = "auth_timeout";
    public const string BadSignature = "bad_signature";
    public const string DeviceIdMismatch = "device_id_mismatch";
    public const string NotAllowed = "not_allowed";
    public const string EnrollmentInvalid = "enrollment_invalid";
    public const string Replaced = "replaced";
    public const string Revoked = "revoked";
    public const string SlowConsumer = "slow_consumer";
    public const string ServerShutdown = "server_shutdown";
    public const string TooManyConnections = "too_many_connections";
}

/// <summary>WebSocket close status codes (4000-4999 are application defined).</summary>
public static class BrokerCloseCodes
{
    public const int ProtocolError = 4400;
    public const int BadSignature = 4401;
    public const int DeviceIdMismatch = 4402;
    public const int NotAllowed = 4403;
    public const int EnrollmentInvalid = 4404;
    public const int AuthTimeout = 4408;
    public const int Replaced = 4409;
    public const int Revoked = 4410;
    public const int MessageTooBig = 4413;
    public const int SlowConsumer = 4429;

    /// <summary>Close codes after which the client must not reconnect automatically.</summary>
    public static bool IsTerminal(int code) =>
        code is BadSignature or DeviceIdMismatch or NotAllowed or EnrollmentInvalid or Replaced or Revoked;
}

/// <summary>Flat wire DTO for every broker message. Unused fields are omitted.</summary>
public sealed class BrokerWireMessage
{
    [JsonPropertyName("type")] public string? Type { get; set; }
    [JsonPropertyName("nonce")] public byte[]? Nonce { get; set; }
    [JsonPropertyName("serverTime")] public long? ServerTime { get; set; }
    [JsonPropertyName("deviceId")] public string? DeviceId { get; set; }
    [JsonPropertyName("publicKey")] public byte[]? PublicKey { get; set; }
    [JsonPropertyName("signature")] public byte[]? Signature { get; set; }
    [JsonPropertyName("enrollmentToken")] public string? EnrollmentToken { get; set; }
    [JsonPropertyName("to")] public string? To { get; set; }
    [JsonPropertyName("from")] public string? From { get; set; }
    [JsonPropertyName("requestId")] public string? RequestId { get; set; }
    [JsonPropertyName("ttlSeconds")] public int? TtlSeconds { get; set; }
    [JsonPropertyName("payload")] public byte[]? Payload { get; set; }
    [JsonPropertyName("status")] public string? Status { get; set; }
    [JsonPropertyName("code")] public string? Code { get; set; }
    [JsonPropertyName("maxPayloadBytes")] public int? MaxPayloadBytes { get; set; }
}

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(BrokerWireMessage))]
public sealed partial class BrokerJsonContext : JsonSerializerContext
{
}
