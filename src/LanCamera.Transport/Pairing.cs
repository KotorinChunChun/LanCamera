using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Agreement.Srp;
using Org.BouncyCastle.Crypto.Digests;
using Org.BouncyCastle.Math;
using Org.BouncyCastle.Security;

namespace LanCamera.Transport;

/// <summary>
/// A single-use pairing window opened by an explicit user action on the PIN-displaying device.
/// The PIN is never stored beyond this object and never used directly as a key (SRP-6a).
/// </summary>
public sealed class PairingWindow
{
    public const int MaxAttempts = 5;
    private readonly object _gate = new();
    private readonly long _deadlineTimestamp;
    private int _failures;
    private int _inFlight;
    private string? _closedReason;

    internal PairingWindow(string pin, TimeSpan lifetime, PeerPermissions grantToRemote, byte[] salt, BigInteger verifier)
    {
        Pin = pin;
        GrantToRemote = grantToRemote;
        ExpiresAt = DateTimeOffset.Now + lifetime;
        _deadlineTimestamp = Stopwatch.GetTimestamp() + (long)(lifetime.TotalSeconds * Stopwatch.Frequency);
        Salt = salt;
        Verifier = verifier;
    }

    /// <summary>6-digit PIN to show to the user. Do not log it.</summary>
    public string Pin { get; }

    public DateTimeOffset ExpiresAt { get; }

    /// <summary>Permissions this device grants to the peer that pairs through this window.</summary>
    public PeerPermissions GrantToRemote { get; }

    public int RemainingAttempts
    {
        get
        {
            lock (_gate)
            {
                return MaxAttempts - _failures;
            }
        }
    }

    public bool IsOpen
    {
        get
        {
            lock (_gate)
            {
                CheckExpiryLocked();
                return _closedReason is null;
            }
        }
    }

    /// <summary>Why the window closed: "paired", "attempts-exhausted", "expired", "closed", "replaced"; null while open.</summary>
    public string? ClosedReason
    {
        get
        {
            lock (_gate)
            {
                CheckExpiryLocked();
                return _closedReason;
            }
        }
    }

    internal byte[] Salt { get; }

    internal BigInteger Verifier { get; }

    internal bool TryBeginAttempt()
    {
        lock (_gate)
        {
            CheckExpiryLocked();
            if (_closedReason is not null || _inFlight >= MaxAttempts - _failures)
            {
                return false;
            }
            _inFlight++;
            return true;
        }
    }

    internal void AbortAttempt()
    {
        lock (_gate)
        {
            _inFlight--;
        }
    }

    internal int Fail()
    {
        lock (_gate)
        {
            _inFlight--;
            _failures++;
            if (_failures >= MaxAttempts && _closedReason is null)
            {
                _closedReason = "attempts-exhausted";
            }
            return MaxAttempts - _failures;
        }
    }

    internal bool TryComplete()
    {
        lock (_gate)
        {
            _inFlight--;
            CheckExpiryLocked();
            if (_closedReason is not null)
            {
                return false;
            }
            _closedReason = "paired";
            return true;
        }
    }

    internal void Close(string reason)
    {
        lock (_gate)
        {
            _closedReason ??= reason;
        }
    }

    private void CheckExpiryLocked()
    {
        if (_closedReason is null && Stopwatch.GetTimestamp() >= _deadlineTimestamp)
        {
            _closedReason = "expired";
        }
    }
}

/// <summary>Owns the (at most one) pairing window of a listener and runs the server side of pairing.</summary>
public sealed class PairingCoordinator
{
    private readonly object _gate = new();
    private readonly DeviceIdentity _identity;
    private readonly TrustStore _trustStore;
    private readonly ILogger _logger;
    private PairingWindow? _window;

    internal PairingCoordinator(DeviceIdentity identity, TrustStore trustStore, ILogger logger)
    {
        _identity = identity;
        _trustStore = trustStore;
        _logger = logger;
    }

    /// <summary>Raised after a peer paired successfully and was added to the trust store.</summary>
    public event Action<TrustedPeer>? PeerPaired;

    /// <summary>The open window, or null if none is open (closed, used, exhausted or expired).</summary>
    public PairingWindow? CurrentWindow
    {
        get
        {
            lock (_gate)
            {
                return _window is { IsOpen: true } w ? w : null;
            }
        }
    }

    /// <summary>Opens a new window (closing any previous one). Peers paired through it get <see cref="PeerPermissions.ViewStreams"/>.</summary>
    public PairingWindow Open(TimeSpan lifetime) => Open(lifetime, PeerPermissions.ViewStreams);

    public PairingWindow Open(TimeSpan lifetime, PeerPermissions grantToRemote)
    {
        if (lifetime <= TimeSpan.Zero || lifetime > TimeSpan.FromMinutes(30))
        {
            throw new ArgumentOutOfRangeException(nameof(lifetime));
        }
        var pin = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6", CultureInfo.InvariantCulture);
        var salt = RandomNumberGenerator.GetBytes(32);
        var verifier = PairingProtocol.CreateVerifier(salt, pin);
        var window = new PairingWindow(pin, lifetime, grantToRemote, salt, verifier);
        lock (_gate)
        {
            _window?.Close("replaced");
            _window = window;
        }
        _logger.LogInformation("Pairing window opened for {Seconds} s", (int)lifetime.TotalSeconds);
        return window;
    }

    public void Close()
    {
        lock (_gate)
        {
            _window?.Close("closed");
            _window = null;
        }
    }

    internal async Task HandleAsync(Stream stream, (string DeviceId, string Fingerprint, byte[] CertificateDer) remote, string remoteName, CancellationToken cancellationToken)
    {
        var window = CurrentWindow;
        if (window is null || !window.TryBeginAttempt())
        {
            await ControlFraming.WriteAsync(stream, ControlMessage.Internal(WireTypes.Reject, new PairingProtocol.RejectBody("pairing-closed")), cancellationToken).ConfigureAwait(false);
            return;
        }

        var settled = false;
        try
        {
            var server = new Srp6Server();
            server.Init(Srp6StandardGroups.rfc5054_2048, window.Verifier, new Sha256Digest(), new SecureRandom());
            var b = server.GenerateServerCredentials();
            await ControlFraming.WriteAsync(stream, ControlMessage.Internal(WireTypes.PairChallenge,
                new PairingProtocol.ChallengeBody(window.Salt, b.ToByteArrayUnsigned(), _identity.DisplayName)), cancellationToken).ConfigureAwait(false);

            var header = new byte[4];
            var response = await ControlFraming.ReadAsync(stream, header, cancellationToken).ConfigureAwait(false)
                ?? throw new TransportProtocolException("Connection closed during pairing.");
            if (response.Type != WireTypes.PairResponse)
            {
                throw new TransportProtocolException("Only pairing messages are accepted on a pairing connection.");
            }
            var body = response.GetBody<PairingProtocol.ResponseBody>();
            if (body?.A is null || body.M1 is null || body.Mac is null)
            {
                throw new TransportProtocolException("Malformed pairing response.");
            }

            bool pinOk;
            BigInteger? secret = null;
            try
            {
                secret = server.CalculateSecret(new BigInteger(1, body.A));
                pinOk = server.VerifyClientEvidenceMessage(new BigInteger(1, body.M1));
            }
            catch (CryptoException)
            {
                pinOk = false;
            }
            if (!pinOk)
            {
                settled = true;
                var remaining = window.Fail();
                _logger.LogWarning("Pairing attempt from {DeviceId} failed (wrong PIN), {Remaining} attempts left", ControlConnection.ShortId(remote.DeviceId), remaining);
                await SendFailureAsync(stream, "wrong-pin", remaining, cancellationToken).ConfigureAwait(false);
                return;
            }

            var confirmKey = PairingProtocol.DeriveConfirmKey(secret!, window.Salt);
            try
            {
                var transcript = new PairingProtocol.Transcript(remote.DeviceId, _identity.DeviceId, remote.Fingerprint, _identity.FingerprintHex);
                var expected = PairingProtocol.ComputeMac(confirmKey, "client", transcript);
                if (!CryptographicOperations.FixedTimeEquals(expected, body.Mac))
                {
                    settled = true;
                    var remaining = window.Fail();
                    _logger.LogWarning("Pairing attempt from {DeviceId} failed (channel binding mismatch), {Remaining} attempts left", ControlConnection.ShortId(remote.DeviceId), remaining);
                    await SendFailureAsync(stream, "channel-binding", remaining, cancellationToken).ConfigureAwait(false);
                    return;
                }
                settled = true;
                if (!window.TryComplete())
                {
                    await SendFailureAsync(stream, "pairing-closed", 0, cancellationToken).ConfigureAwait(false);
                    return;
                }

                var peer = new TrustedPeer(remote.DeviceId, PairingProtocol.CleanName(remoteName), remote.Fingerprint, window.GrantToRemote, DateTimeOffset.UtcNow, remote.CertificateDer);
                _trustStore.AddOrUpdate(peer);
                lock (_gate)
                {
                    if (ReferenceEquals(_window, window))
                    {
                        _window = null;
                    }
                }
                var m2 = server.CalculateServerEvidenceMessage();
                var mac = PairingProtocol.ComputeMac(confirmKey, "server", transcript);
                await ControlFraming.WriteAsync(stream, ControlMessage.Internal(WireTypes.PairResult,
                    new PairingProtocol.ResultBody(true, null, 0, m2.ToByteArrayUnsigned(), mac)), cancellationToken).ConfigureAwait(false);
                _logger.LogInformation("Paired with {DeviceId}", ControlConnection.ShortId(remote.DeviceId));
                PeerPaired?.Invoke(peer);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(confirmKey);
            }
        }
        finally
        {
            if (!settled)
            {
                window.AbortAttempt();
            }
        }
    }

    private static Task SendFailureAsync(Stream stream, string reason, int remaining, CancellationToken cancellationToken) =>
        ControlFraming.WriteAsync(stream, ControlMessage.Internal(WireTypes.PairResult,
            new PairingProtocol.ResultBody(false, reason, remaining, null, null)), cancellationToken);
}

/// <summary>
/// SRP-6a (RFC 5054 2048-bit group, SHA-256) plus a key-confirmation MAC bound to both TLS certificates.
/// </summary>
internal static class PairingProtocol
{
    private static readonly byte[] SrpIdentity = "lancamera-pair"u8.ToArray();
    private static readonly byte[] Label = "lancamera-pair-v1"u8.ToArray();

    public static BigInteger CreateVerifier(byte[] salt, string pin)
    {
        var generator = new Srp6VerifierGenerator();
        generator.Init(Srp6StandardGroups.rfc5054_2048, new Sha256Digest());
        var password = Encoding.UTF8.GetBytes(pin);
        try
        {
            return generator.GenerateVerifier(salt, SrpIdentity, password);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(password);
        }
    }

    public static (BigInteger A, BigInteger M1, BigInteger S, Srp6Client Client) RunClient(byte[] salt, byte[] serverB, string pin)
    {
        var client = new Srp6Client();
        client.Init(Srp6StandardGroups.rfc5054_2048, new Sha256Digest(), new SecureRandom());
        var password = Encoding.UTF8.GetBytes(pin);
        try
        {
            var a = client.GenerateClientCredentials(salt, SrpIdentity, password);
            var s = client.CalculateSecret(new BigInteger(1, serverB));
            var m1 = client.CalculateClientEvidenceMessage();
            return (a, m1, s, client);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(password);
        }
    }

    /// <summary>Confirmation key = HKDF-SHA256(ikm = SRP premaster secret S, salt = SRP salt).</summary>
    public static byte[] DeriveConfirmKey(BigInteger premasterSecret, byte[] salt)
    {
        var ikm = premasterSecret.ToByteArrayUnsigned();
        try
        {
            return HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, 32, salt, "lancamera-pair-v1 confirm"u8.ToArray());
        }
        finally
        {
            CryptographicOperations.ZeroMemory(ikm);
        }
    }

    /// <summary>HMAC-SHA256(K, label || role || clientId || serverId || clientCertFp || serverCertFp), each length-prefixed.</summary>
    public static byte[] ComputeMac(byte[] confirmKey, string role, Transcript transcript)
    {
        using var buffer = new MemoryStream();
        Append(buffer, Label);
        Append(buffer, Encoding.ASCII.GetBytes(role));
        Append(buffer, Encoding.ASCII.GetBytes(transcript.ClientDeviceId));
        Append(buffer, Encoding.ASCII.GetBytes(transcript.ServerDeviceId));
        Append(buffer, Convert.FromHexString(transcript.ClientFingerprint));
        Append(buffer, Convert.FromHexString(transcript.ServerFingerprint));
        return HMACSHA256.HashData(confirmKey, buffer.ToArray());
    }

    public static string CleanName(string? name)
    {
        var cleaned = ControlConnection.Sanitize(name).Trim();
        return cleaned.Length == 0 ? "LanCamera" : cleaned;
    }

    private static void Append(MemoryStream buffer, byte[] value)
    {
        Span<byte> length = stackalloc byte[2];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16BigEndian(length, checked((ushort)value.Length));
        buffer.Write(length);
        buffer.Write(value);
    }

    public sealed record Transcript(string ClientDeviceId, string ServerDeviceId, string ClientFingerprint, string ServerFingerprint);

    public sealed record HelloBody(int V, string Mode, string? Name);

    public sealed record WelcomeBody(string Name);

    public sealed record RejectBody(string Reason);

    public sealed record ChallengeBody(byte[] Salt, byte[] B, string Name);

    public sealed record ResponseBody(byte[]? A, byte[]? M1, byte[]? Mac);

    public sealed record ResultBody(bool Ok, string? Reason, int Remaining, byte[]? M2, byte[]? Mac);
}
