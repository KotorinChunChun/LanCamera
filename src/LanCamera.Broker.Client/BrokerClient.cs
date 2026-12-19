using System.Collections.Concurrent;
using System.Net.Security;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace LanCamera.Broker.Client;

public enum BrokerState
{
    /// <summary>Not started (or disposed). No name resolution or traffic happens in this state.</summary>
    Disabled = 0,
    Connecting,
    Online,
    /// <summary>Disconnected; reconnecting with backoff.</summary>
    Offline,
    /// <summary>The broker refused this device (not registered, bad key, revoked, replaced). No automatic retry.</summary>
    Rejected,
}

public enum SendStatus
{
    Delivered,
    Queued,
    Rejected,
    Offline,
    Timeout,
}

public sealed record SendResult(SendStatus Status, string? Reason)
{
    public bool Accepted => Status is SendStatus.Delivered or SendStatus.Queued;
}

public sealed class BrokerClientOptions
{
    /// <summary>Broker base URI (https://host:port/) or full wss://host:port/v1/connect. Plain http/ws is refused.</summary>
    public required Uri ServerUri { get; init; }
    public required string DeviceId { get; init; }
    public required byte[] PublicKeySpki { get; init; }

    /// <summary>ECDSA P-256 / SHA-256 signature over the given bytes (P1363 or DER).</summary>
    public required Func<ReadOnlySpan<byte>, byte[]> Sign { get; init; }

    /// <summary>One-time enrollment token for first registration (optional).</summary>
    public string? EnrollmentToken { get; init; }

    /// <summary>
    /// Replaces OS certificate validation (e.g. pin a test certificate). When null the OS chain and
    /// host name validation is used. There is intentionally no option to ignore certificate errors.
    /// </summary>
    public Func<X509Certificate2, bool>? ServerCertificateValidator { get; init; }

    public TimeSpan ReconnectMin { get; init; } = TimeSpan.FromMilliseconds(500);
    public TimeSpan ReconnectMax { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan AckTimeout { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan KeepAliveInterval { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan KeepAliveTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Validator that accepts exactly the given certificate (SHA-256 of DER).</summary>
    public static Func<X509Certificate2, bool> PinCertificate(X509Certificate2 expected)
    {
        ArgumentNullException.ThrowIfNull(expected);
        var pin = SHA256.HashData(expected.RawData);
        return cert => CryptographicOperations.FixedTimeEquals(SHA256.HashData(cert.RawData), pin);
    }
}

/// <summary>
/// Client for the optional LanCamera broker. Constructing this type performs no I/O; nothing is
/// resolved or sent until <see cref="StartAsync"/>. Broker failures never throw into the caller
/// once started: they surface via <see cref="State"/>/<see cref="StateChanged"/> and <see cref="SendResult"/>.
/// </summary>
public sealed class BrokerClient : IAsyncDisposable
{
    private readonly BrokerClientOptions _options;
    private readonly Uri _connectUri;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<SendResult>> _pendingAcks = new(StringComparer.Ordinal);
    private readonly Lock _stateGate = new();
    private readonly List<TaskCompletionSource> _onlineWaiters = [];
    private Task? _loop;
    private ClientWebSocket? _socket;
    private BrokerState _state = BrokerState.Disabled;
    private int _disposed;

    public BrokerClient(BrokerClientOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.ServerUri);
        ArgumentNullException.ThrowIfNull(options.Sign);
        ArgumentNullException.ThrowIfNull(options.PublicKeySpki);
        if (!BrokerProtocol.IsValidDeviceId(options.DeviceId))
        {
            throw new ArgumentException("DeviceId must be 32 lowercase hex characters", nameof(options));
        }
        if (BrokerProtocol.ComputeDeviceId(options.PublicKeySpki) != options.DeviceId)
        {
            throw new ArgumentException("DeviceId does not match PublicKeySpki", nameof(options));
        }
        if (options.ReconnectMin <= TimeSpan.Zero || options.ReconnectMax < options.ReconnectMin)
        {
            throw new ArgumentException("invalid reconnect range", nameof(options));
        }
        _options = options;
        _connectUri = BuildConnectUri(options.ServerUri);
    }

    public BrokerState State
    {
        get
        {
            lock (_stateGate)
            {
                return _state;
            }
        }
    }

    /// <summary>Last state reason (reason code), if any.</summary>
    public string? LastReason { get; private set; }

    /// <summary>Raised on every state transition with an optional reason code. Handler exceptions are swallowed.</summary>
    public event Action<BrokerState, string?>? StateChanged;

    /// <summary>Raised for every delivered payload (from, requestId, payload). Handler exceptions are swallowed.</summary>
    public event Action<string, string, byte[]>? Delivered;

    /// <summary>Raised when the broker discarded a queued request of ours (requestId, to).</summary>
    public event Action<string, string>? Expired;

    /// <summary>Converts https→wss and appends /v1/connect. Throws for any non-TLS scheme.</summary>
    public static Uri BuildConnectUri(Uri serverUri)
    {
        ArgumentNullException.ThrowIfNull(serverUri);
        if (!serverUri.IsAbsoluteUri)
        {
            throw new ArgumentException("ServerUri must be absolute", nameof(serverUri));
        }
        var scheme = serverUri.Scheme.ToLowerInvariant();
        if (scheme is not ("https" or "wss"))
        {
            throw new ArgumentException("Broker URI must use https or wss", nameof(serverUri));
        }
        if (!string.IsNullOrEmpty(serverUri.UserInfo))
        {
            throw new ArgumentException("Broker URI must not contain credentials", nameof(serverUri));
        }
        var b = new UriBuilder(serverUri) { Scheme = "wss", Query = string.Empty, Fragment = string.Empty };
        if (b.Port == 443 && serverUri.IsDefaultPort) b.Port = -1;
        var path = b.Path.TrimEnd('/');
        if (!path.EndsWith(BrokerProtocol.ConnectPath, StringComparison.Ordinal))
        {
            path += BrokerProtocol.ConnectPath;
        }
        b.Path = path;
        return b.Uri;
    }

    /// <summary>Starts the background connect/reconnect loop and returns immediately.</summary>
    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_stateGate)
        {
            if (_loop is not null)
            {
                return Task.CompletedTask;
            }
            _loop = Task.Run(() => RunAsync(_lifetime.Token), CancellationToken.None);
        }
        return Task.CompletedTask;
    }

    /// <summary>Waits until the client is online. Throws if it becomes <see cref="BrokerState.Rejected"/>.</summary>
    public async Task WaitUntilOnlineAsync(CancellationToken cancellationToken)
    {
        TaskCompletionSource tcs;
        lock (_stateGate)
        {
            if (_state == BrokerState.Online) return;
            if (_state == BrokerState.Rejected) throw new InvalidOperationException("broker rejected: " + LastReason);
            tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _onlineWaiters.Add(tcs);
        }
        await tcs.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Sends an opaque payload to <paramref name="to"/>. Never throws for broker/network failures;
    /// invalid arguments throw <see cref="ArgumentException"/>.
    /// </summary>
    public async Task<SendResult> SendAsync(string to, string requestId, ReadOnlyMemory<byte> payload, TimeSpan ttl,
        CancellationToken cancellationToken)
    {
        if (!BrokerProtocol.IsValidDeviceId(to)) throw new ArgumentException("invalid device id", nameof(to));
        if (!BrokerProtocol.IsValidRequestId(requestId)) throw new ArgumentException("invalid request id", nameof(requestId));
        if (payload.Length > BrokerProtocol.MaxPayloadBytes) throw new ArgumentException("payload too large", nameof(payload));
        var ttlSeconds = (int)Math.Ceiling(ttl.TotalSeconds);
        if (ttlSeconds is < BrokerProtocol.MinTtlSeconds or > BrokerProtocol.MaxTtlSeconds)
        {
            throw new ArgumentOutOfRangeException(nameof(ttl), "ttl must be 1..60 seconds");
        }
        var socket = _socket;
        if (State != BrokerState.Online || socket is null)
        {
            return new SendResult(SendStatus.Offline, null);
        }
        var tcs = new TaskCompletionSource<SendResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_pendingAcks.TryAdd(requestId, tcs))
        {
            return new SendResult(SendStatus.Rejected, BrokerReasons.DuplicateRequest);
        }
        try
        {
            var msg = new BrokerWireMessage
            {
                Type = BrokerMessageTypes.Send,
                To = to,
                RequestId = requestId,
                TtlSeconds = ttlSeconds,
                Payload = payload.ToArray(),
            };
            if (!await TrySendAsync(socket, msg, cancellationToken).ConfigureAwait(false))
            {
                return new SendResult(SendStatus.Offline, null);
            }
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(_options.AckTimeout);
            try
            {
                return await tcs.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return new SendResult(SendStatus.Timeout, null);
            }
        }
        finally
        {
            _pendingAcks.TryRemove(new KeyValuePair<string, TaskCompletionSource<SendResult>>(requestId, tcs));
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await _lifetime.CancelAsync().ConfigureAwait(false);
        var socket = _socket;
        if (socket is not null)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", cts.Token).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // best effort
            }
            socket.Abort();
        }
        if (_loop is not null)
        {
            try
            {
                await _loop.ConfigureAwait(false);
            }
            catch (Exception)
            {
                // loop never throws by design; be defensive
            }
        }
        FailPendingAcks(SendStatus.Offline, null);
        SetState(BrokerState.Disabled, "disposed");
        _lifetime.Dispose();
        _sendLock.Dispose();
    }

    private async Task RunAsync(CancellationToken ct)
    {
        var delay = _options.ReconnectMin;
        while (!ct.IsCancellationRequested)
        {
            SetState(BrokerState.Connecting, null);
            var (wasOnline, terminal, reason) = await ConnectAndServeAsync(ct).ConfigureAwait(false);
            FailPendingAcks(SendStatus.Offline, reason);
            if (ct.IsCancellationRequested) break;
            if (terminal)
            {
                SetState(BrokerState.Rejected, reason);
                return;
            }
            SetState(BrokerState.Offline, reason);
            if (wasOnline) delay = _options.ReconnectMin;
            // full jitter in [delay/2, delay]
            var jittered = TimeSpan.FromMilliseconds(delay.TotalMilliseconds * (0.5 + (RandomNumberGenerator.GetInt32(0, 1000) / 2000.0)));
            try
            {
                await Task.Delay(jittered, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            delay = TimeSpan.FromMilliseconds(Math.Min(delay.TotalMilliseconds * 2, _options.ReconnectMax.TotalMilliseconds));
        }
    }

    private async Task<(bool WasOnline, bool Terminal, string? Reason)> ConnectAndServeAsync(CancellationToken ct)
    {
        var socket = new ClientWebSocket();
        var wasOnline = false;
        try
        {
            socket.Options.KeepAliveInterval = _options.KeepAliveInterval;
            socket.Options.KeepAliveTimeout = _options.KeepAliveTimeout;
            var validator = _options.ServerCertificateValidator;
            socket.Options.RemoteCertificateValidationCallback = (_, cert, _, errors) =>
            {
                if (cert is null) return false;
                if (validator is null) return errors == SslPolicyErrors.None;
                try
                {
                    if (cert is X509Certificate2 c2) return validator(c2);
                    using var c3 = X509CertificateLoader.LoadCertificate(cert.GetRawCertData());
                    return validator(c3);
                }
                catch (Exception)
                {
                    return false;
                }
            };

            using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                connectCts.CancelAfter(_options.ConnectTimeout);
                await socket.ConnectAsync(_connectUri, connectCts.Token).ConfigureAwait(false);

                var buffer = new byte[BrokerProtocol.MaxMessageBytes];
                var challenge = await ReceiveAsync(socket, buffer, connectCts.Token).ConfigureAwait(false);
                if (challenge is null) return (false, IsTerminalClose(socket), CloseReason(socket));
                if (challenge.Type != BrokerMessageTypes.Challenge || challenge.Nonce is not { Length: BrokerProtocol.NonceBytes })
                {
                    return (false, false, BrokerReasons.ProtocolError);
                }
                byte[] signature;
                try
                {
                    signature = _options.Sign(BrokerProtocol.BuildHelloSigningInput(challenge.Nonce, _options.DeviceId));
                }
                catch (Exception)
                {
                    return (false, true, "sign_failed");
                }
                var hello = new BrokerWireMessage
                {
                    Type = BrokerMessageTypes.Hello,
                    DeviceId = _options.DeviceId,
                    PublicKey = _options.PublicKeySpki,
                    Signature = signature,
                    EnrollmentToken = _options.EnrollmentToken,
                };
                if (!await TrySendAsync(socket, hello, connectCts.Token).ConfigureAwait(false))
                {
                    return (false, false, "send_failed");
                }
                var welcome = await ReceiveAsync(socket, buffer, connectCts.Token).ConfigureAwait(false);
                if (welcome is null) return (false, IsTerminalClose(socket), CloseReason(socket));
                if (welcome.Type != BrokerMessageTypes.Welcome)
                {
                    return (false, false, BrokerReasons.ProtocolError);
                }

                _socket = socket;
                wasOnline = true;
                SetState(BrokerState.Online, null);

                while (!ct.IsCancellationRequested)
                {
                    var msg = await ReceiveAsync(socket, buffer, ct).ConfigureAwait(false);
                    if (msg is null) break;
                    Dispatch(msg);
                }
            }
            return (wasOnline, IsTerminalClose(socket), CloseReason(socket) ?? "disconnected");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return (wasOnline, false, "stopped");
        }
        catch (OperationCanceledException)
        {
            return (wasOnline, false, "connect_timeout");
        }
        catch (WebSocketException ex)
        {
            return (wasOnline, false, IsTlsFailure(ex) ? "tls_failed" : "network_error");
        }
        catch (Exception)
        {
            return (wasOnline, false, "network_error");
        }
        finally
        {
            _socket = null;
            socket.Abort();
            socket.Dispose();
        }
    }

    private static bool IsTlsFailure(Exception ex)
    {
        for (Exception? e = ex; e is not null; e = e.InnerException)
        {
            if (e is System.Security.Authentication.AuthenticationException) return true;
        }
        return false;
    }

    private void Dispatch(BrokerWireMessage msg)
    {
        switch (msg.Type)
        {
            case BrokerMessageTypes.Deliver:
                if (msg.From is not null && msg.RequestId is not null && msg.Payload is not null
                    && BrokerProtocol.IsValidDeviceId(msg.From) && BrokerProtocol.IsValidRequestId(msg.RequestId))
                {
                    var handler = Delivered;
                    if (handler is not null)
                    {
                        foreach (var d in handler.GetInvocationList().Cast<Action<string, string, byte[]>>())
                        {
                            try
                            {
                                d(msg.From, msg.RequestId, msg.Payload);
                            }
                            catch (Exception)
                            {
                                // isolate the broker loop from consumer failures
                            }
                        }
                    }
                }
                break;
            case BrokerMessageTypes.Ack:
                if (msg.RequestId is not null && _pendingAcks.TryGetValue(msg.RequestId, out var tcs))
                {
                    tcs.TrySetResult(new SendResult(msg.Status == BrokerReasons.Queued ? SendStatus.Queued : SendStatus.Delivered, msg.Status));
                }
                break;
            case BrokerMessageTypes.Error:
                if (msg.RequestId is not null && _pendingAcks.TryGetValue(msg.RequestId, out var etcs))
                {
                    etcs.TrySetResult(new SendResult(SendStatus.Rejected, msg.Code));
                }
                break;
            case BrokerMessageTypes.Expired:
                if (msg.RequestId is not null && msg.To is not null)
                {
                    try
                    {
                        Expired?.Invoke(msg.RequestId, msg.To);
                    }
                    catch (Exception)
                    {
                        // ignore
                    }
                }
                break;
            default:
                break; // forward compatible: ignore unknown types
        }
    }

    private async Task<bool> TrySendAsync(ClientWebSocket socket, BrokerWireMessage msg, CancellationToken ct)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(msg, BrokerJsonContext.Default.BrokerWireMessage);
        try
        {
            await _sendLock.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
        try
        {
            await socket.SendAsync(bytes, WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return false;
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private static async Task<BrokerWireMessage?> ReceiveAsync(ClientWebSocket socket, byte[] buffer, CancellationToken ct)
    {
        var count = 0;
        while (true)
        {
            if (count >= buffer.Length)
            {
                await CloseQuietly(socket, BrokerCloseCodes.MessageTooBig, BrokerReasons.MessageTooBig).ConfigureAwait(false);
                return null;
            }
            var r = await socket.ReceiveAsync(buffer.AsMemory(count), ct).ConfigureAwait(false);
            if (r.MessageType == WebSocketMessageType.Close)
            {
                return null;
            }
            if (r.MessageType != WebSocketMessageType.Text)
            {
                await CloseQuietly(socket, BrokerCloseCodes.ProtocolError, BrokerReasons.ProtocolError).ConfigureAwait(false);
                return null;
            }
            count += r.Count;
            if (r.EndOfMessage) break;
        }
        try
        {
            return JsonSerializer.Deserialize(buffer.AsSpan(0, count), BrokerJsonContext.Default.BrokerWireMessage);
        }
        catch (JsonException)
        {
            await CloseQuietly(socket, BrokerCloseCodes.ProtocolError, BrokerReasons.ProtocolError).ConfigureAwait(false);
            return null;
        }
    }

    private static async Task CloseQuietly(WebSocket socket, int code, string reason)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            await socket.CloseOutputAsync((WebSocketCloseStatus)code, reason, cts.Token).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // ignore
        }
    }

    private static bool IsTerminalClose(WebSocket socket) =>
        socket.CloseStatus is { } s && BrokerCloseCodes.IsTerminal((int)s);

    private static string? CloseReason(WebSocket socket) =>
        socket.CloseStatus is null ? null : (string.IsNullOrEmpty(socket.CloseStatusDescription) ? ((int)socket.CloseStatus).ToString(System.Globalization.CultureInfo.InvariantCulture) : socket.CloseStatusDescription);

    private void FailPendingAcks(SendStatus status, string? reason)
    {
        foreach (var kv in _pendingAcks)
        {
            kv.Value.TrySetResult(new SendResult(status, reason));
        }
    }

    private void SetState(BrokerState state, string? reason)
    {
        List<TaskCompletionSource>? waiters = null;
        lock (_stateGate)
        {
            if (_state == state && LastReason == reason) return;
            _state = state;
            LastReason = reason;
            if (state is BrokerState.Online or BrokerState.Rejected or BrokerState.Disabled && _onlineWaiters.Count > 0)
            {
                waiters = [.. _onlineWaiters];
                _onlineWaiters.Clear();
            }
        }
        if (waiters is not null)
        {
            foreach (var w in waiters)
            {
                if (state == BrokerState.Online) w.TrySetResult();
                else w.TrySetException(new InvalidOperationException("broker " + state + ": " + reason));
            }
        }
        try
        {
            StateChanged?.Invoke(state, reason);
        }
        catch (Exception)
        {
            // ignore subscriber failures
        }
    }
}
