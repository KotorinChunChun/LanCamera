using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;

namespace LanCamera.Transport;

/// <summary>
/// An authenticated control channel to a trusted device (TLS 1.3, mutual authentication).
/// Closes immediately when the peer is removed from the <see cref="TrustStore"/>.
/// </summary>
public sealed class ControlConnection : IAsyncDisposable
{
    internal static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(1);
    internal static readonly TimeSpan HeartbeatTimeout = TimeSpan.FromSeconds(3);
    private const int MaxBacklog = 1024;

    private readonly Stream _stream;
    private readonly IDisposable _socketOwner;
    private readonly TrustStore _trustStore;
    private readonly ILogger _logger;
    private readonly string _remoteFingerprint;
    private readonly Channel<byte[]> _outgoing = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(4096)
    {
        SingleReader = true,
        FullMode = BoundedChannelFullMode.Wait,
    });
    private readonly ConcurrentDictionary<string, TaskCompletionSource<ControlMessage>> _pending = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _cts = new();
    private readonly object _dispatchGate = new();
    private readonly object _closeGate = new();
    private Action<ControlConnection, ControlMessage>? _messageReceived;
    private Action<ControlConnection, string>? _closed;
    private Queue<ControlMessage>? _backlog = new();
    private long _lastReceivedTimestamp = Stopwatch.GetTimestamp();
    private long _lastRttTicks = -1;
    private readonly ClockOffset _clock = new();
    private string? _closeReason;
    private Task _writerTask = Task.CompletedTask;
    private int _started;

    internal ControlConnection(Stream stream, IDisposable socketOwner, string remoteDeviceId, string remoteDisplayName,
        string remoteFingerprint, IPEndPoint remoteEndPoint, IPEndPoint? localEndPoint, TrustStore trustStore, ILogger logger)
    {
        _stream = stream;
        _socketOwner = socketOwner;
        RemoteDeviceId = remoteDeviceId;
        RemoteDisplayName = remoteDisplayName;
        _remoteFingerprint = remoteFingerprint;
        RemoteEndPoint = remoteEndPoint;
        LocalEndPoint = localEndPoint;
        _trustStore = trustStore;
        _logger = logger;
    }

    public string RemoteDeviceId { get; }

    public string RemoteDisplayName { get; }

    public IPEndPoint RemoteEndPoint { get; }

    /// <summary>The local address/port of this connection (identifies the local interface that reached the peer).</summary>
    public IPEndPoint? LocalEndPoint { get; }

    /// <summary>Round-trip time of the latest heartbeat, or null before the first pong.</summary>
    public TimeSpan? LastRtt
    {
        get
        {
            var ticks = Interlocked.Read(ref _lastRttTicks);
            return ticks < 0 ? null : TimeSpan.FromTicks(ticks);
        }
    }

    /// <summary>How far the peer's monotonic clock (100 ns since its boot) is ahead of ours, or null while unknown
    /// (before the first pong, or a peer older than v0.1.1).</summary>
    public long? RemoteClockOffset100ns => _clock.Value;

    private static long Clock100ns(long timestamp) =>
        (timestamp / Stopwatch.Frequency * 10_000_000) + (timestamp % Stopwatch.Frequency * 10_000_000 / Stopwatch.Frequency);

    public bool IsClosed => Volatile.Read(ref _closeReason) is not null;

    /// <summary>The close reason, or null while open.</summary>
    public string? CloseReason => Volatile.Read(ref _closeReason);

    /// <summary>
    /// Raised for every received message that is not a response to <see cref="RequestAsync"/>. Messages received
    /// before the first handler is attached are buffered and delivered to it. Handlers run on the reader loop
    /// in order; keep them short.
    /// </summary>
    public event Action<ControlConnection, ControlMessage>? MessageReceived
    {
        add
        {
            lock (_dispatchGate)
            {
                _messageReceived += value;
                if (_backlog is { } backlog && value is not null)
                {
                    _backlog = null;
                    while (backlog.TryDequeue(out var message))
                    {
                        InvokeHandler(value, message);
                    }
                }
            }
        }
        remove
        {
            lock (_dispatchGate)
            {
                _messageReceived -= value;
            }
        }
    }

    /// <summary>Raised once with the reason when the connection closes. Attaching after close invokes immediately.</summary>
    public event Action<ControlConnection, string>? Closed
    {
        add
        {
            string? reason;
            lock (_closeGate)
            {
                reason = _closeReason;
                if (reason is null)
                {
                    _closed += value;
                    return;
                }
            }
            value?.Invoke(this, reason);
        }
        remove
        {
            lock (_closeGate)
            {
                _closed -= value;
            }
        }
    }

    public async Task SendAsync(ControlMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (ControlMessage.IsReserved(message.Type))
        {
            throw new ArgumentException("Message types starting with 'lc.' are reserved.", nameof(message));
        }
        var bytes = message.Serialize();
        await EnqueueAsync(bytes, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Sends a request and waits for the message whose ReplyTo equals its Id (assigned if null).</summary>
    public async Task<ControlMessage> RequestAsync(ControlMessage message, TimeSpan timeout, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message.Id is null)
        {
            message = message with { Id = Guid.NewGuid().ToString("N") };
        }
        var tcs = new TaskCompletionSource<ControlMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_pending.TryAdd(message.Id!, tcs))
        {
            throw new ArgumentException("A request with the same Id is pending.", nameof(message));
        }
        try
        {
            await SendAsync(message, cancellationToken).ConfigureAwait(false);
            return await tcs.Task.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _pending.TryRemove(message.Id!, out _);
        }
    }

    public async ValueTask DisposeAsync()
    {
        Close("local-closed");
        try
        {
            await _writerTask.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException or IOException or ObjectDisposedException)
        {
        }
        ShutdownTransport();
        _cts.Dispose();
    }

    internal void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0)
        {
            return;
        }
        _trustStore.PeerRevoked += OnPeerRevoked;
        if (!_trustStore.TryGet(RemoteDeviceId, out var peer) || !string.Equals(peer.FingerprintHex, _remoteFingerprint, StringComparison.Ordinal))
        {
            Close("revoked");
            return;
        }
        _writerTask = Task.Run(WriteLoopAsync);
        _ = Task.Run(ReadLoopAsync);
        _ = Task.Run(HeartbeatLoopAsync);
    }

    internal void Close(string reason)
    {
        Action<ControlConnection, string>? handlers;
        lock (_closeGate)
        {
            if (_closeReason is not null)
            {
                return;
            }
            Volatile.Write(ref _closeReason, reason);
            handlers = _closed;
            _closed = null;
        }
        _trustStore.PeerRevoked -= OnPeerRevoked;
        _logger.LogInformation("Control connection to {DeviceId} closed: {Reason}", ShortId(RemoteDeviceId), reason);

        // Tell the peer why (best effort), then stop writing. Nothing else is sent or delivered after this point.
        if (!reason.StartsWith("remote", StringComparison.Ordinal) && reason != "io-error")
        {
            try
            {
                _outgoing.Writer.TryWrite(ControlMessage.Internal(WireTypes.Bye, new ByeBody(reason)).Serialize());
            }
            catch (ArgumentException)
            {
            }
        }
        _outgoing.Writer.TryComplete();
        try
        {
            _cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
        foreach (var pending in _pending.Values)
        {
            pending.TrySetException(new IOException("Control connection closed: " + reason));
        }
        // Give the writer a moment to flush the bye, then drop the transport.
        _ = _writerTask.WaitAsync(TimeSpan.FromMilliseconds(250)).ContinueWith(_ => ShutdownTransport(), TaskScheduler.Default);
        if (handlers is not null)
        {
            try
            {
                handlers(this, reason);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Closed handler failed");
            }
        }
    }

    internal static string ShortId(string deviceId) => deviceId.Length > 8 ? deviceId[..8] : deviceId;

    private void ShutdownTransport()
    {
        try
        {
            _stream.Dispose();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
        }
        _socketOwner.Dispose();
    }

    private async ValueTask EnqueueAsync(byte[] bytes, CancellationToken cancellationToken)
    {
        if (IsClosed)
        {
            throw new IOException("Control connection closed: " + CloseReason);
        }
        try
        {
            await _outgoing.Writer.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        }
        catch (ChannelClosedException ex)
        {
            throw new IOException("Control connection closed: " + CloseReason, ex);
        }
    }

    private void OnPeerRevoked(TrustedPeer peer)
    {
        if (string.Equals(peer.DeviceId, RemoteDeviceId, StringComparison.Ordinal))
        {
            Close("revoked");
        }
    }

    private async Task WriteLoopAsync()
    {
        var reader = _outgoing.Reader;
        try
        {
            while (await reader.WaitToReadAsync().ConfigureAwait(false))
            {
                while (reader.TryRead(out var bytes))
                {
                    await _stream.WriteAsync(bytes).ConfigureAwait(false);
                }
                await _stream.FlushAsync().ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException or NotSupportedException)
        {
            Close("io-error");
        }
    }

    private async Task ReadLoopAsync()
    {
        var header = new byte[4];
        var token = _cts.Token;
        try
        {
            while (!token.IsCancellationRequested)
            {
                var message = await ControlFraming.ReadAsync(_stream, header, token).ConfigureAwait(false);
                if (message is null)
                {
                    Close("remote-closed");
                    return;
                }
                if (IsClosed)
                {
                    return;
                }
                Volatile.Write(ref _lastReceivedTimestamp, Stopwatch.GetTimestamp());
                HandleIncoming(message);
            }
        }
        catch (TransportProtocolException ex)
        {
            Close("protocol-error: " + ex.Message);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException or System.Security.Authentication.AuthenticationException)
        {
            Close(IsClosed ? "local-closed" : "remote-closed");
        }
    }

    private void HandleIncoming(ControlMessage message)
    {
        if (ControlMessage.IsReserved(message.Type))
        {
            switch (message.Type)
            {
                case WireTypes.Ping:
                    // "t" is echoed as it came; "clock" lets the other side place our capture times on its own clock.
                    if (message.Body.ValueKind == System.Text.Json.JsonValueKind.Object
                        && message.Body.TryGetProperty("t", out var echo) && echo.TryGetInt64(out var theirs))
                        _outgoing.Writer.TryWrite(ControlMessage.Internal(WireTypes.Pong, new PongBody(theirs, Clock100ns(Stopwatch.GetTimestamp()))).Serialize());
                    return;
                case WireTypes.Pong:
                    if (message.Body.ValueKind == System.Text.Json.JsonValueKind.Object
                        && message.Body.TryGetProperty("t", out var t) && t.TryGetInt64(out var sent))
                    {
                        var received = Stopwatch.GetTimestamp();
                        var elapsed = Stopwatch.GetElapsedTime(sent, received);
                        if (elapsed >= TimeSpan.Zero && elapsed < TimeSpan.FromMinutes(1))
                        {
                            Interlocked.Exchange(ref _lastRttTicks, elapsed.Ticks);
                            if (message.Body.TryGetProperty("clock", out var c) && c.TryGetInt64(out var clock) && clock >= 0)
                                _clock.Record(clock - (Clock100ns(received) - (elapsed.Ticks / 2)), elapsed.Ticks);
                        }
                    }
                    return;
                case WireTypes.Bye:
                    var reason = "remote-closed";
                    if (message.Body.ValueKind == System.Text.Json.JsonValueKind.Object
                        && message.Body.TryGetProperty("reason", out var r) && r.ValueKind == System.Text.Json.JsonValueKind.String)
                    {
                        reason = "remote-closed: " + Sanitize(r.GetString());
                    }
                    Close(reason);
                    return;
                default:
                    Close("protocol-error: unexpected " + Sanitize(message.Type));
                    return;
            }
        }

        if (message.ReplyTo is not null)
        {
            if (_pending.TryRemove(message.ReplyTo, out var tcs))
            {
                tcs.TrySetResult(message);
            }
            return;
        }

        lock (_dispatchGate)
        {
            if (_backlog is { } backlog)
            {
                if (backlog.Count >= MaxBacklog)
                {
                    Close("protocol-error: backlog overflow");
                    return;
                }
                backlog.Enqueue(message);
                return;
            }
            if (_messageReceived is { } handler)
            {
                InvokeHandler(handler, message);
            }
        }
    }

    private void InvokeHandler(Action<ControlConnection, ControlMessage> handler, ControlMessage message)
    {
        try
        {
            handler(this, message);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "MessageReceived handler failed for {Type}", message.Type);
        }
    }

    private async Task HeartbeatLoopAsync()
    {
        var token = _cts.Token;
        var nextPing = Stopwatch.GetTimestamp();
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(100));
        try
        {
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
            {
                var now = Stopwatch.GetTimestamp();
                if (Stopwatch.GetElapsedTime(Volatile.Read(ref _lastReceivedTimestamp), now) > HeartbeatTimeout)
                {
                    Close("heartbeat-timeout");
                    return;
                }
                if (now >= nextPing)
                {
                    nextPing = now + (long)(HeartbeatInterval.TotalSeconds * Stopwatch.Frequency);
                    _outgoing.Writer.TryWrite(ControlMessage.Internal(WireTypes.Ping, new PingBody(now)).Serialize());
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    internal static string Sanitize(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }
        var trimmed = text.Length > 64 ? text[..64] : text;
        return new string([.. trimmed.Where(c => !char.IsControl(c))]);
    }

    private sealed record PingBody(long T);

    private sealed record PongBody(long T, long Clock);

    private sealed record ByeBody(string Reason);
}

internal static class WireTypes
{
    public const string Hello = "lc.hello";
    public const string Welcome = "lc.welcome";
    public const string Reject = "lc.reject";
    public const string Ping = "lc.ping";
    public const string Pong = "lc.pong";
    public const string Bye = "lc.bye";
    public const string PairChallenge = "lc.pair.challenge";
    public const string PairResponse = "lc.pair.response";
    public const string PairResult = "lc.pair.result";
}
