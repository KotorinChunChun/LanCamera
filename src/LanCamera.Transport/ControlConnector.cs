using System.Net;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LanCamera.Transport;

public sealed class ControlConnectorOptions
{
    /// <summary>Upper bound for TCP connect + TLS + hello (+ pairing exchange).</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Pairing only: the certificate the peer must have (upper-case hex). Another device is told nothing.</summary>
    public string? ExpectedFingerprint { get; init; }

    public ILogger? Logger { get; init; }
}

public static class ControlConnector
{
    private static readonly ControlConnectorOptions DefaultOptions = new();

    /// <summary>
    /// Connects to a trusted device. Fails with <see cref="TransportAuthenticationException"/> unless the device ID
    /// derived from the peer certificate equals <paramref name="expectedDeviceId"/> and its fingerprint matches the trust store.
    /// </summary>
    public static Task<ControlConnection> ConnectAsync(IPEndPoint endPoint, DeviceIdentity identity, TrustStore trustStore, string expectedDeviceId, CancellationToken cancellationToken) =>
        ConnectAsync(endPoint, identity, trustStore, expectedDeviceId, DefaultOptions, cancellationToken);

    public static async Task<ControlConnection> ConnectAsync(IPEndPoint endPoint, DeviceIdentity identity, TrustStore trustStore, string expectedDeviceId,
        ControlConnectorOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(endPoint);
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(trustStore);
        ArgumentNullException.ThrowIfNull(expectedDeviceId);
        ArgumentNullException.ThrowIfNull(options);
        var logger = options.Logger ?? NullLogger.Instance;
        if (!trustStore.TryGet(expectedDeviceId, out var expectedPeer))
        {
            throw new TransportAuthenticationException("The device is not paired.");
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(options.Timeout);
        var (client, ssl) = await Tls.ConnectAsync(endPoint, Tls.CreateContext(identity), timeout.Token).ConfigureAwait(false);
        var handedOver = false;
        try
        {
            var (certificate, remoteId, fingerprint) = Tls.RemoteIdentity(ssl);
            certificate.Dispose();
            if (!string.Equals(remoteId, expectedDeviceId, StringComparison.Ordinal))
            {
                throw new TransportAuthenticationException("The peer is a different device than expected.");
            }
            if (!string.Equals(fingerprint, expectedPeer.FingerprintHex, StringComparison.Ordinal))
            {
                throw new TransportAuthenticationException("The peer certificate does not match the paired certificate.");
            }

            await ControlFraming.WriteAsync(ssl, ControlMessage.Internal(WireTypes.Hello, new PairingProtocol.HelloBody(1, "session", identity.DisplayName)), timeout.Token).ConfigureAwait(false);
            var reply = await ControlFraming.ReadAsync(ssl, new byte[4], timeout.Token).ConfigureAwait(false);
            if (reply is null || reply.Type == WireTypes.Reject)
            {
                var reason = reply?.GetBody<PairingProtocol.RejectBody>()?.Reason ?? "closed";
                throw new TransportAuthenticationException("The peer rejected the connection: " + ControlConnection.Sanitize(reason));
            }
            if (reply.Type != WireTypes.Welcome)
            {
                throw new TransportProtocolException("Expected welcome.");
            }
            var connection = new ControlConnection(ssl, client, remoteId, expectedPeer.DisplayName, fingerprint, endPoint, (IPEndPoint?)client.Client.LocalEndPoint, trustStore, logger);
            handedOver = true;
            connection.Start();
            return connection;
        }
        finally
        {
            if (!handedOver)
            {
                await ssl.DisposeAsync().ConfigureAwait(false);
                client.Dispose();
            }
        }
    }

    /// <summary>
    /// Pairs with the device that shows <paramref name="pin"/>. On success the peer is added to <paramref name="trustStore"/>
    /// with <paramref name="grantToRemote"/> and returned. The PIN is never sent; SRP-6a proves knowledge of it.
    /// </summary>
    public static Task<TrustedPeer> PairAsync(IPEndPoint endPoint, DeviceIdentity identity, TrustStore trustStore, string pin, PeerPermissions grantToRemote, CancellationToken cancellationToken) =>
        PairAsync(endPoint, identity, trustStore, pin, grantToRemote, DefaultOptions, cancellationToken);

    public static async Task<TrustedPeer> PairAsync(IPEndPoint endPoint, DeviceIdentity identity, TrustStore trustStore, string pin, PeerPermissions grantToRemote,
        ControlConnectorOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(endPoint);
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(trustStore);
        ArgumentNullException.ThrowIfNull(pin);
        ArgumentNullException.ThrowIfNull(options);
        if (pin.Length != 6 || !pin.All(char.IsAsciiDigit))
        {
            throw new ArgumentException("The PIN must be 6 digits.", nameof(pin));
        }
        var logger = options.Logger ?? NullLogger.Instance;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(options.Timeout);
        var (client, ssl) = await Tls.ConnectAsync(endPoint, Tls.CreateContext(identity), timeout.Token).ConfigureAwait(false);
        try
        {
            var (certificate, remoteId, fingerprint) = Tls.RemoteIdentity(ssl);
            var remoteDer = certificate.RawData;
            certificate.Dispose();
            if (options.ExpectedFingerprint is { } expected && !string.Equals(fingerprint, expected, StringComparison.OrdinalIgnoreCase))
            {
                throw new PairingFailedException("different-device", 0);
            }
            var header = new byte[4];
            await ControlFraming.WriteAsync(ssl, ControlMessage.Internal(WireTypes.Hello, new PairingProtocol.HelloBody(1, "pair", identity.DisplayName)), timeout.Token).ConfigureAwait(false);
            var first = await ControlFraming.ReadAsync(ssl, header, timeout.Token).ConfigureAwait(false)
                ?? throw new TransportAuthenticationException("The peer closed the connection.");
            if (first.Type == WireTypes.Reject)
            {
                throw new PairingFailedException(ControlConnection.Sanitize(first.GetBody<PairingProtocol.RejectBody>()?.Reason), 0);
            }
            if (first.Type != WireTypes.PairChallenge)
            {
                throw new TransportProtocolException("Expected pairing challenge.");
            }
            var challenge = first.GetBody<PairingProtocol.ChallengeBody>();
            if (challenge?.Salt is not { Length: >= 16 } || challenge.B is null)
            {
                throw new TransportProtocolException("Malformed pairing challenge.");
            }

            PairingProtocol.Offer?[] offers = [new(challenge.Salt, challenge.B), .. (challenge.More ?? []).Take(PairingWindow.MaxPins - 1)];
            if (offers.Any(o => o is not { Salt.Length: >= 16, B: not null }))
            {
                throw new TransportProtocolException("Malformed pairing challenge.");
            }

            var srp = new Org.BouncyCastle.Crypto.Agreement.Srp.Srp6Client[offers.Length];
            var confirmKeys = new byte[offers.Length][];
            var proofs = new PairingProtocol.Proof[offers.Length];
            var transcript = new PairingProtocol.Transcript(identity.DeviceId, remoteId, identity.FingerprintHex, fingerprint);
            try
            {
                for (var i = 0; i < offers.Length; i++)
                {
                    var (a, m1, k, srpClient) = PairingProtocol.RunClient(offers[i]!.Salt, offers[i]!.B, pin);
                    srp[i] = srpClient;
                    confirmKeys[i] = PairingProtocol.DeriveConfirmKey(k, offers[i]!.Salt);
                    proofs[i] = new PairingProtocol.Proof(a.ToByteArrayUnsigned(), m1.ToByteArrayUnsigned(), PairingProtocol.ComputeMac(confirmKeys[i], "client", transcript));
                }
            }
            catch (Org.BouncyCastle.Crypto.CryptoException ex)
            {
                throw new TransportAuthenticationException("Invalid SRP parameters from peer.", ex);
            }

            try
            {
                var response = new PairingProtocol.ResponseBody(proofs[0].A, proofs[0].M1, proofs[0].Mac, proofs.Length > 1 ? proofs[1..] : null);
                await ControlFraming.WriteAsync(ssl, ControlMessage.Internal(WireTypes.PairResponse, response), timeout.Token).ConfigureAwait(false);
                var resultMessage = await ControlFraming.ReadAsync(ssl, header, timeout.Token).ConfigureAwait(false)
                    ?? throw new TransportAuthenticationException("The peer closed the connection.");
                if (resultMessage.Type != WireTypes.PairResult)
                {
                    throw new TransportProtocolException("Expected pairing result.");
                }
                var result = resultMessage.GetBody<PairingProtocol.ResultBody>() ?? throw new TransportProtocolException("Malformed pairing result.");
                if (!result.Ok)
                {
                    throw new PairingFailedException(ControlConnection.Sanitize(result.Reason), result.Remaining);
                }
                if (result.Index < 0 || result.Index >= offers.Length)
                {
                    throw new TransportProtocolException("Malformed pairing result.");
                }
                bool serverOk;
                try
                {
                    serverOk = result.M2 is not null && srp[result.Index].VerifyServerEvidenceMessage(new Org.BouncyCastle.Math.BigInteger(1, result.M2));
                }
                catch (Org.BouncyCastle.Crypto.CryptoException)
                {
                    serverOk = false;
                }
                if (!serverOk || result.Mac is null
                    || !System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(result.Mac, PairingProtocol.ComputeMac(confirmKeys[result.Index], "server", transcript)))
                {
                    throw new TransportAuthenticationException("The peer failed key confirmation.");
                }
            }
            finally
            {
                foreach (var key in confirmKeys)
                {
                    System.Security.Cryptography.CryptographicOperations.ZeroMemory(key);
                }
            }

            var peer = new TrustedPeer(remoteId, PairingProtocol.CleanName(challenge.Name), fingerprint, grantToRemote, DateTimeOffset.UtcNow, remoteDer);
            trustStore.AddOrUpdate(peer);
            logger.LogInformation("Paired with {DeviceId}", ControlConnection.ShortId(remoteId));
            return peer;
        }
        finally
        {
            await ssl.DisposeAsync().ConfigureAwait(false);
            client.Dispose();
        }
    }
}
