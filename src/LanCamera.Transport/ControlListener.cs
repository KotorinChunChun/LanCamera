using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LanCamera.Transport;

public sealed class ControlListenerOptions
{
    public IPAddress BindAddress { get; init; } = IPAddress.Loopback;

    /// <summary>0 selects a free port.</summary>
    public int Port { get; init; }

    /// <summary>Requires a loopback bind address and drops non-loopback peers immediately.</summary>
    public bool LoopbackOnly { get; init; }

    /// <summary>Upper bound for TLS + hello (+ pairing exchange).</summary>
    public TimeSpan HandshakeTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Maximum number of connections that are still in the handshake.</summary>
    public int MaxPendingHandshakes { get; init; } = 32;

    /// <summary>Pending handshakes allowed from one source address (one LAN host cannot take all slots).</summary>
    public int MaxPendingHandshakesPerAddress { get; init; } = 4;

    public ILogger? Logger { get; init; }
}

/// <summary>
/// Accepts TLS control connections. <see cref="Accepted"/> is raised only for trusted, mutually authenticated peers;
/// untrusted peers can only run the pairing exchange while a <see cref="PairingWindow"/> is open.
/// </summary>
public sealed class ControlListener : IAsyncDisposable
{
    private readonly DeviceIdentity _identity;
    private readonly TrustStore _trustStore;
    private readonly ControlListenerOptions _options;
    private readonly ILogger _logger;
    private readonly SslStreamCertificateContext _certificateContext;
    private readonly CancellationTokenSource _cts = new();
    private readonly TcpListener _listener;
    private readonly HashSet<ControlConnection> _connections = [];
    private int _pendingHandshakes;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<IPAddress, int> _pendingByAddress = new();
    private Task _acceptTask = Task.CompletedTask;
    private bool _started;

    public ControlListener(DeviceIdentity identity, TrustStore trustStore, ControlListenerOptions options)
    {
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(trustStore);
        ArgumentNullException.ThrowIfNull(options);
        if (options.LoopbackOnly && !IPAddress.IsLoopback(options.BindAddress))
        {
            throw new ArgumentException("LoopbackOnly requires a loopback bind address.", nameof(options));
        }
        _identity = identity;
        _trustStore = trustStore;
        _options = options;
        _logger = options.Logger ?? NullLogger.Instance;
        _certificateContext = Tls.CreateContext(identity);
        _listener = new TcpListener(options.BindAddress, options.Port);
        Pairing = new PairingCoordinator(identity, trustStore, _logger);
    }

    /// <summary>Raised for each established connection to a trusted peer. The connection is already running.</summary>
    public event Func<ControlConnection, Task>? Accepted;

    public PairingCoordinator Pairing { get; }

    public IPEndPoint LocalEndPoint => (IPEndPoint)_listener.LocalEndpoint;

    /// <summary>Connections currently open.</summary>
    public IReadOnlyList<ControlConnection> Connections
    {
        get
        {
            lock (_connections)
            {
                return [.. _connections];
            }
        }
    }

    public void Start()
    {
        if (_started)
        {
            return;
        }
        _started = true;
        _listener.Server.ExclusiveAddressUse = true;
        _listener.Start();
        _acceptTask = Task.Run(AcceptLoopAsync);
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync().ConfigureAwait(false);
        _listener.Stop();
        try
        {
            await _acceptTask.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
        {
        }
        foreach (var connection in Connections)
        {
            await connection.DisposeAsync().ConfigureAwait(false);
        }
        Pairing.Close();
        _listener.Dispose();
        _cts.Dispose();
    }

    private async Task AcceptLoopAsync()
    {
        var token = _cts.Token;
        while (!token.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
            {
                return;
            }
            catch (SocketException ex)
            {
                _logger.LogWarning("Accept failed: {Error}", ex.SocketErrorCode);
                continue;
            }
            _ = Task.Run(() => HandleClientAsync(client, token), CancellationToken.None);
        }
    }

    private void ReleaseAddress(IPAddress address)
    {
        while (_pendingByAddress.TryGetValue(address, out var n))
        {
            if (n <= 1 ? _pendingByAddress.TryRemove(new KeyValuePair<IPAddress, int>(address, n)) : _pendingByAddress.TryUpdate(address, n - 1, n)) return;
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken listenerToken)
    {
        var remote = (IPEndPoint)client.Client.RemoteEndPoint!;
        if (_options.LoopbackOnly && !IPAddress.IsLoopback(remote.Address))
        {
            client.Dispose();
            return;
        }
        if (Interlocked.Increment(ref _pendingHandshakes) > _options.MaxPendingHandshakes)
        {
            Interlocked.Decrement(ref _pendingHandshakes);
            client.Dispose();
            return;
        }
        // Loopback is exempt: every local process (test profile nodes) shares one address.
        var limited = !IPAddress.IsLoopback(remote.Address);
        if (limited && _pendingByAddress.AddOrUpdate(remote.Address, 1, (_, n) => n + 1) > _options.MaxPendingHandshakesPerAddress)
        {
            ReleaseAddress(remote.Address);
            Interlocked.Decrement(ref _pendingHandshakes);
            client.Dispose();
            return;
        }

        ControlConnection? connection = null;
        SslStream? ssl = null;
        try
        {
            client.NoDelay = true;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(listenerToken);
            timeout.CancelAfter(_options.HandshakeTimeout);
            ssl = new SslStream(client.GetStream(), leaveInnerStreamOpen: false);
            await ssl.AuthenticateAsServerAsync(Tls.ServerOptions(_certificateContext), timeout.Token).ConfigureAwait(false);
            var (certificate, remoteId, fingerprint) = Tls.RemoteIdentity(ssl);
            var remoteDer = certificate.RawData;
            certificate.Dispose();

            var header = new byte[4];
            var hello = await ControlFraming.ReadAsync(ssl, header, timeout.Token).ConfigureAwait(false);
            if (hello is null || hello.Type != WireTypes.Hello)
            {
                throw new TransportProtocolException("Expected hello.");
            }
            var helloBody = hello.GetBody<PairingProtocol.HelloBody>() ?? throw new TransportProtocolException("Malformed hello.");
            switch (helloBody.Mode)
            {
                case "session":
                    if (!_trustStore.TryGet(remoteId, out var peer) || !string.Equals(peer.FingerprintHex, fingerprint, StringComparison.Ordinal))
                    {
                        _logger.LogWarning("Rejected untrusted device {DeviceId} from {Remote}", ControlConnection.ShortId(remoteId), remote);
                        await ControlFraming.WriteAsync(ssl, ControlMessage.Internal(WireTypes.Reject, new PairingProtocol.RejectBody("not-trusted")), timeout.Token).ConfigureAwait(false);
                        return;
                    }
                    await ControlFraming.WriteAsync(ssl, ControlMessage.Internal(WireTypes.Welcome, new PairingProtocol.WelcomeBody(_identity.DisplayName)), timeout.Token).ConfigureAwait(false);
                    connection = new ControlConnection(ssl, client, remoteId, peer.DisplayName, fingerprint, remote, (IPEndPoint?)client.Client.LocalEndPoint, _trustStore, _logger);
                    break;
                case "pair":
                    await Pairing.HandleAsync(ssl, (remoteId, fingerprint, remoteDer), helloBody.Name ?? string.Empty, timeout.Token).ConfigureAwait(false);
                    return;
                default:
                    throw new TransportProtocolException("Unknown hello mode.");
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or TransportProtocolException or TransportAuthenticationException
            or System.Security.Authentication.AuthenticationException or ObjectDisposedException or System.Text.Json.JsonException or System.Security.Cryptography.CryptographicException)
        {
            _logger.LogInformation("Handshake with {Remote} failed: {Error}", remote, ex.GetType().Name);
        }
        finally
        {
            if (limited) ReleaseAddress(remote.Address);
            Interlocked.Decrement(ref _pendingHandshakes);
            if (connection is null)
            {
                if (ssl is not null)
                {
                    await ssl.DisposeAsync().ConfigureAwait(false);
                }
                client.Dispose();
            }
        }

        if (connection is not null)
        {
            lock (_connections)
            {
                _connections.Add(connection);
            }
            connection.Closed += (c, _) =>
            {
                lock (_connections)
                {
                    _connections.Remove(c);
                }
            };
            connection.Start();
            if (Accepted is { } accepted)
            {
                foreach (var handler in accepted.GetInvocationList().Cast<Func<ControlConnection, Task>>())
                {
                    try
                    {
                        await handler(connection).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Accepted handler failed");
                    }
                }
            }
        }
    }
}
