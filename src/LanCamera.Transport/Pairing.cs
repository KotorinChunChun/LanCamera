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

/// <summary>One PIN of a waiting window. The PIN is never used directly as a key (SRP-6a).</summary>
public sealed class PairingPin
{
    internal PairingPin(string pin, DateTimeOffset expiresAt, long created, TimeSpan lifetime)
    {
        Pin = pin;
        ExpiresAt = expiresAt;
        Created = created;
        Lifetime = lifetime;
        Salt = RandomNumberGenerator.GetBytes(32);
        Verifier = PairingProtocol.CreateVerifier(Salt, pin);
    }

    /// <summary>6-digit PIN to show to the user. Do not log it.</summary>
    public string Pin { get; }

    public DateTimeOffset ExpiresAt { get; }

    internal long Created { get; }

    internal TimeSpan Lifetime { get; }

    internal byte[] Salt { get; }

    internal BigInteger Verifier { get; }
}

/// <summary>
/// A pairing window opened by an explicit user action on the PIN-displaying device; it closes after one device paired.
/// With a renewal interval it stays open until closed: a new PIN is added at every interval, and each PIN is accepted
/// until its own lifetime ends. Wrong attempts are counted over all PINs.
/// </summary>
public sealed class PairingWindow
{
    public const int MaxAttempts = 5;
    /// <summary>More PINs than this are never accepted at the same time.</summary>
    internal const int MaxPins = 2;
    private readonly object _gate = new();
    private readonly TimeProvider _clock;
    private readonly TimeSpan _lifetime;
    private readonly TimeSpan? _renewEvery;
    private readonly List<PairingPin> _pins = []; // newest first
    private int _failures;
    private int _inFlight;
    private string? _closedReason;

    internal PairingWindow(TimeSpan lifetime, TimeSpan? renewEvery, PeerPermissions grantToRemote, TimeProvider clock)
    {
        _clock = clock;
        _lifetime = lifetime;
        _renewEvery = renewEvery;
        GrantToRemote = grantToRemote;
        AddPinLocked();
    }

    /// <summary>The newest PIN. Do not log it.</summary>
    public string Pin => Newest().Pin;

    /// <summary>When the newest PIN ends.</summary>
    public DateTimeOffset ExpiresAt => Newest().ExpiresAt;

    /// <summary>The PINs accepted now, newest first; empty once the window is closed.</summary>
    public IReadOnlyList<PairingPin> Pins
    {
        get
        {
            lock (_gate)
            {
                UpdateLocked();
                return _closedReason is null ? [.. _pins] : [];
            }
        }
    }

    /// <summary>The device that paired through this window.</summary>
    public TrustedPeer? PairedPeer { get; private set; }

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
                UpdateLocked();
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
                UpdateLocked();
                return _closedReason;
            }
        }
    }

    /// <summary>The PINs this attempt may prove, newest first; null when no attempt is possible.</summary>
    internal IReadOnlyList<PairingPin>? TryBeginAttempt()
    {
        lock (_gate)
        {
            UpdateLocked();
            if (_closedReason is not null || _inFlight >= MaxAttempts - _failures)
            {
                return null;
            }
            _inFlight++;
            return [.. _pins];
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

    internal bool TryComplete(PairingPin pin, TrustedPeer peer)
    {
        lock (_gate)
        {
            _inFlight--;
            UpdateLocked();
            if (_closedReason is not null || !_pins.Contains(pin))
            {
                return false;
            }
            PairedPeer = peer;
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

    private PairingPin Newest()
    {
        lock (_gate)
        {
            UpdateLocked();
            return _pins[0];
        }
    }

    // No timer: whoever looks at the window (the screen, or a device that connects) brings it up to date.
    private void UpdateLocked()
    {
        if (_closedReason is not null)
        {
            return;
        }
        if (_renewEvery is { } every)
        {
            if (_clock.GetElapsedTime(_pins[0].Created) >= every)
            {
                AddPinLocked();
            }
            _pins.RemoveAll(p => _clock.GetElapsedTime(p.Created) >= p.Lifetime);
        }
        else if (_clock.GetElapsedTime(_pins[0].Created) >= _lifetime)
        {
            _closedReason = "expired";
        }
    }

    private void AddPinLocked()
    {
        string pin;
        do
        {
            pin = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6", CultureInfo.InvariantCulture);
        }
        while (_pins.Any(p => p.Pin == pin));
        _pins.Insert(0, new PairingPin(pin, _clock.GetLocalNow() + _lifetime, _clock.GetTimestamp(), _lifetime));
        if (_pins.Count > MaxPins)
        {
            _pins.RemoveRange(MaxPins, _pins.Count - MaxPins);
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

    internal TimeProvider Clock { get; set; } = TimeProvider.System;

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

    /// <param name="renewEvery">Null: one PIN, and the window ends with it. Otherwise a new PIN is added at this interval until the window is closed.</param>
    public PairingWindow Open(TimeSpan lifetime, PeerPermissions grantToRemote, TimeSpan? renewEvery = null)
    {
        if (lifetime <= TimeSpan.Zero || lifetime > TimeSpan.FromMinutes(30))
        {
            throw new ArgumentOutOfRangeException(nameof(lifetime));
        }
        // At most two PINs at once: the older one ends when the third is made.
        if (renewEvery is { } every && (every <= TimeSpan.Zero || every * PairingWindow.MaxPins < lifetime))
        {
            throw new ArgumentOutOfRangeException(nameof(renewEvery));
        }
        var window = new PairingWindow(lifetime, renewEvery, grantToRemote, Clock);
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
        if (window?.TryBeginAttempt() is not { } pins)
        {
            await ControlFraming.WriteAsync(stream, ControlMessage.Internal(WireTypes.Reject, new PairingProtocol.RejectBody("pairing-closed")), cancellationToken).ConfigureAwait(false);
            return;
        }

        var settled = false;
        try
        {
            // The peer does not tell which PIN it uses, so each accepted PIN gets its own challenge. Peers up to v0.1.2
            // know only the first one, the newest PIN.
            var servers = new Srp6Server[pins.Count];
            var offers = new PairingProtocol.Offer[pins.Count];
            for (var i = 0; i < pins.Count; i++)
            {
                servers[i] = new Srp6Server();
                servers[i].Init(Srp6StandardGroups.rfc5054_2048, pins[i].Verifier, new Sha256Digest(), new SecureRandom());
                offers[i] = new PairingProtocol.Offer(pins[i].Salt, servers[i].GenerateServerCredentials().ToByteArrayUnsigned());
            }
            await ControlFraming.WriteAsync(stream, ControlMessage.Internal(WireTypes.PairChallenge,
                new PairingProtocol.ChallengeBody(offers[0].Salt, offers[0].B, _identity.DisplayName, offers.Length > 1 ? offers[1..] : null)), cancellationToken).ConfigureAwait(false);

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

            var proofs = new List<PairingProtocol.Proof?> { new(body.A, body.M1, body.Mac) };
            proofs.AddRange((body.More ?? []).Take(pins.Count - 1));
            var index = -1;
            BigInteger? secret = null;
            for (var i = 0; i < proofs.Count && index < 0; i++)
            {
                if (proofs[i] is not { A: not null, M1: not null, Mac: not null } proof)
                {
                    throw new TransportProtocolException("Malformed pairing response.");
                }
                try
                {
                    secret = servers[i].CalculateSecret(new BigInteger(1, proof.A));
                    if (servers[i].VerifyClientEvidenceMessage(new BigInteger(1, proof.M1)))
                    {
                        index = i;
                    }
                }
                catch (CryptoException)
                {
                    // Not this PIN.
                }
            }
            if (index < 0)
            {
                settled = true;
                var remaining = window!.Fail();
                _logger.LogWarning("Pairing attempt from {DeviceId} failed (wrong PIN), {Remaining} attempts left", ControlConnection.ShortId(remote.DeviceId), remaining);
                await SendFailureAsync(stream, "wrong-pin", remaining, cancellationToken).ConfigureAwait(false);
                return;
            }

            var confirmKey = PairingProtocol.DeriveConfirmKey(secret!, pins[index].Salt);
            try
            {
                var transcript = new PairingProtocol.Transcript(remote.DeviceId, _identity.DeviceId, remote.Fingerprint, _identity.FingerprintHex);
                var expected = PairingProtocol.ComputeMac(confirmKey, "client", transcript);
                if (!CryptographicOperations.FixedTimeEquals(expected, proofs[index]!.Mac))
                {
                    settled = true;
                    var remaining = window!.Fail();
                    _logger.LogWarning("Pairing attempt from {DeviceId} failed (channel binding mismatch), {Remaining} attempts left", ControlConnection.ShortId(remote.DeviceId), remaining);
                    await SendFailureAsync(stream, "channel-binding", remaining, cancellationToken).ConfigureAwait(false);
                    return;
                }
                settled = true;
                var peer = new TrustedPeer(remote.DeviceId, PairingProtocol.CleanName(remoteName), remote.Fingerprint, window!.GrantToRemote, DateTimeOffset.UtcNow, remote.CertificateDer);
                if (!window.TryComplete(pins[index], peer))
                {
                    await SendFailureAsync(stream, "pairing-closed", 0, cancellationToken).ConfigureAwait(false);
                    return;
                }

                _trustStore.AddOrUpdate(peer);
                lock (_gate)
                {
                    if (ReferenceEquals(_window, window))
                    {
                        _window = null;
                    }
                }
                var m2 = servers[index].CalculateServerEvidenceMessage();
                var mac = PairingProtocol.ComputeMac(confirmKey, "server", transcript);
                await ControlFraming.WriteAsync(stream, ControlMessage.Internal(WireTypes.PairResult,
                    new PairingProtocol.ResultBody(true, null, 0, m2.ToByteArrayUnsigned(), mac, index)), cancellationToken).ConfigureAwait(false);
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
                window!.AbortAttempt();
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

    /// <summary>Challenge for one PIN.</summary>
    public sealed record Offer(byte[] Salt, byte[] B);

    /// <summary>Answer to one <see cref="Offer"/>.</summary>
    public sealed record Proof(byte[]? A, byte[]? M1, byte[]? Mac);

    /// <summary><paramref name="More"/>: challenges for the other accepted PINs; null from devices older than v0.1.3.</summary>
    public sealed record ChallengeBody(byte[] Salt, byte[] B, string Name, Offer[]? More = null);

    /// <summary><paramref name="More"/>: answers in the order of the challenge; null from devices older than v0.1.3.</summary>
    public sealed record ResponseBody(byte[]? A, byte[]? M1, byte[]? Mac, Proof?[]? More = null);

    /// <summary><paramref name="Index"/>: which challenge was answered correctly.</summary>
    public sealed record ResultBody(bool Ok, string? Reason, int Remaining, byte[]? M2, byte[]? Mac, int Index = 0);
}
