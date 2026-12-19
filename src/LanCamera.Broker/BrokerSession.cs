using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;
using LanCamera.Broker.Client;

namespace LanCamera.Broker;

/// <summary>One authenticated (or authenticating) WebSocket connection.</summary>
internal sealed class BrokerSession
{
    private readonly WebSocket _socket;
    private readonly BrokerHub _hub;
    private readonly ILogger _log;
    private readonly Channel<byte[]> _outbound;
    private int _closeCode;
    private string? _closeReason;

    public BrokerSession(WebSocket socket, BrokerHub hub, ILogger log, int outboundCapacity)
    {
        _socket = socket;
        _hub = hub;
        _log = log;
        ConnectionId = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4));
        _outbound = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(outboundCapacity)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.Wait,
        });
    }

    /// <summary>Short-lived random id used in logs instead of anything identifying.</summary>
    public string ConnectionId { get; }

    public string? DeviceId { get; private set; }

    /// <summary>First 8 hex chars of the device id (for operator logs).</summary>
    public string DeviceTag => DeviceId is null ? "-" : DeviceId[..8];

    public bool TryEnqueue(BrokerWireMessage msg) =>
        Volatile.Read(ref _closeCode) == 0
        && _outbound.Writer.TryWrite(JsonSerializer.SerializeToUtf8Bytes(msg, BrokerJsonContext.Default.BrokerWireMessage));

    /// <summary>Requests a prompt close; queued but unsent messages are dropped. Non-blocking.</summary>
    public void Close(int code, string reason)
    {
        if (Interlocked.CompareExchange(ref _closeCode, code, 0) != 0) return;
        _closeReason = reason;
        _outbound.Writer.TryComplete();
        // watchdog: if the peer never completes the close handshake, unblock the reader
        _ = Task.Delay(TimeSpan.FromSeconds(2)).ContinueWith(_ =>
        {
            if (_socket.State != WebSocketState.Closed) _socket.Abort();
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    public async Task RunAsync(CancellationToken stopping)
    {
        var writer = Task.Run(() => WriteLoopAsync(), CancellationToken.None);
        var reason = "closed";
        try
        {
            reason = await ServeAsync(stopping).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            reason = BrokerReasons.ServerShutdown;
        }
        catch (WebSocketException)
        {
            reason = "network_error";
        }
        catch (Exception ex)
        {
            reason = "internal_error";
            _log.LogWarning("conn {Conn} internal error {ErrorType}", ConnectionId, ex.GetType().Name);
        }
        finally
        {
            _hub.Unregister(this);
            Close(_closeCode != 0 ? _closeCode : (int)WebSocketCloseStatus.NormalClosure, _closeReason ?? reason);
            await writer.ConfigureAwait(false);
            await DrainUntilClosedAsync().ConfigureAwait(false);
        }
        _log.LogInformation("conn {Conn} device {Dev} closed reason {Reason}", ConnectionId, DeviceTag, _closeReason ?? reason);
    }

    private async Task<string> ServeAsync(CancellationToken stopping)
    {
        var buffer = new byte[BrokerProtocol.MaxMessageBytes];
        var nonce = RandomNumberGenerator.GetBytes(BrokerProtocol.NonceBytes);
        TryEnqueue(new BrokerWireMessage
        {
            Type = BrokerMessageTypes.Challenge,
            Nonce = nonce,
            ServerTime = _hub.Now.ToUnixTimeMilliseconds(),
        });

        BrokerWireMessage? hello;
        // Cancelling a WebSocket receive aborts the socket, so the timeout sends a proper close frame
        // instead; the pending receive then completes with the peer's close.
        using (var authTimer = new CancellationTokenSource(TimeSpan.FromSeconds(_hub.Limits.AuthTimeoutSeconds)))
        using (authTimer.Token.Register(() => Reject(BrokerCloseCodes.AuthTimeout, BrokerReasons.AuthTimeout)))
        {
            hello = await ReceiveAsync(buffer, stopping).ConfigureAwait(false);
        }
        if (Volatile.Read(ref _closeCode) == BrokerCloseCodes.AuthTimeout) return BrokerReasons.AuthTimeout;
        if (hello is null) return _closeReason ?? "closed_before_auth";

        var (code, reason, deviceId) = Authenticate(hello, nonce);
        if (code != 0)
        {
            Reject(code, reason);
            return reason;
        }
        DeviceId = deviceId;
        _log.LogInformation("conn {Conn} device {Dev} auth ok ({Outcome})", ConnectionId, DeviceTag, reason);
        _hub.Register(this);
        if (Volatile.Read(ref _closeCode) != 0) return _closeReason ?? "closed";

        while (!stopping.IsCancellationRequested)
        {
            var msg = await ReceiveAsync(buffer, stopping).ConfigureAwait(false);
            if (msg is null) break;
            if (msg.Type != BrokerMessageTypes.Send)
            {
                Close(BrokerCloseCodes.ProtocolError, BrokerReasons.ProtocolError);
                return BrokerReasons.ProtocolError;
            }
            var (ok, result) = _hub.HandleSend(this, msg);
            TryEnqueue(ok
                ? new BrokerWireMessage { Type = BrokerMessageTypes.Ack, RequestId = msg.RequestId, Status = result }
                : new BrokerWireMessage
                {
                    Type = BrokerMessageTypes.Error,
                    RequestId = BrokerProtocol.IsValidRequestId(msg.RequestId) ? msg.RequestId : null,
                    Code = result,
                });
        }
        return _closeReason ?? "client_closed";
    }

    /// <summary>After our close frame, wait briefly for the peer's close so the frame is not lost to a reset.</summary>
    private async Task DrainUntilClosedAsync()
    {
        if (_socket.State == WebSocketState.CloseSent)
        {
            var scratch = new byte[1024];
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try
            {
                while (_socket.State == WebSocketState.CloseSent)
                {
                    var r = await _socket.ReceiveAsync(scratch.AsMemory(), cts.Token).ConfigureAwait(false);
                    if (r.MessageType == WebSocketMessageType.Close) break;
                }
            }
            catch (Exception)
            {
                // timeout or reset
            }
        }
        if (_socket.State != WebSocketState.Closed) _socket.Abort();
    }

    private (int Code, string Reason, string? DeviceId) Authenticate(BrokerWireMessage hello, byte[] nonce)
    {
        if (hello.Type != BrokerMessageTypes.Hello || hello.PublicKey is null || hello.Signature is null
            || !BrokerProtocol.IsValidDeviceId(hello.DeviceId))
        {
            return (BrokerCloseCodes.ProtocolError, BrokerReasons.ProtocolError, null);
        }
        var deviceId = hello.DeviceId!;
        if (hello.PublicKey.Length > BrokerProtocol.MaxPublicKeyBytes
            || !string.Equals(BrokerProtocol.ComputeDeviceId(hello.PublicKey), deviceId, StringComparison.Ordinal))
        {
            return (BrokerCloseCodes.DeviceIdMismatch, BrokerReasons.DeviceIdMismatch, null);
        }
        if (!BrokerProtocol.VerifyEcdsaP256(hello.PublicKey, BrokerProtocol.BuildHelloSigningInput(nonce, deviceId), hello.Signature))
        {
            return (BrokerCloseCodes.BadSignature, BrokerReasons.BadSignature, null);
        }
        return _hub.Registry.Admit(deviceId, hello.EnrollmentToken, _hub.Now) switch
        {
            EnrollOutcome.AlreadyAllowed => (0, "allowed", deviceId),
            EnrollOutcome.Enrolled => (0, "enrolled", deviceId),
            EnrollOutcome.TokenInvalid => (BrokerCloseCodes.EnrollmentInvalid, BrokerReasons.EnrollmentInvalid, null),
            _ => (BrokerCloseCodes.NotAllowed, BrokerReasons.NotAllowed, null),
        };
    }

    private void Reject(int code, string reason)
    {
        _log.LogInformation("conn {Conn} auth rejected reason {Reason}", ConnectionId, reason);
        Close(code, reason);
    }

    private async Task<BrokerWireMessage?> ReceiveAsync(byte[] buffer, CancellationToken ct)
    {
        var count = 0;
        while (true)
        {
            if (count >= buffer.Length)
            {
                Close(BrokerCloseCodes.MessageTooBig, BrokerReasons.MessageTooBig);
                return null;
            }
            var r = await _socket.ReceiveAsync(buffer.AsMemory(count), ct).ConfigureAwait(false);
            if (r.MessageType == WebSocketMessageType.Close) return null;
            if (r.MessageType != WebSocketMessageType.Text)
            {
                Close(BrokerCloseCodes.ProtocolError, BrokerReasons.ProtocolError);
                return null;
            }
            count += r.Count;
            if (r.EndOfMessage) break;
        }
        try
        {
            var msg = JsonSerializer.Deserialize(buffer.AsSpan(0, count), BrokerJsonContext.Default.BrokerWireMessage);
            if (msg is null) Close(BrokerCloseCodes.ProtocolError, BrokerReasons.ProtocolError);
            return msg;
        }
        catch (JsonException)
        {
            Close(BrokerCloseCodes.ProtocolError, BrokerReasons.ProtocolError);
            return null;
        }
    }

    private async Task WriteLoopAsync()
    {
        try
        {
            await foreach (var bytes in _outbound.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                if (Volatile.Read(ref _closeCode) != 0) break; // prompt close: drop the rest
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await _socket.SendAsync(bytes, WebSocketMessageType.Text, true, cts.Token).ConfigureAwait(false);
            }
            var code = Volatile.Read(ref _closeCode);
            if (_socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await _socket.CloseOutputAsync((WebSocketCloseStatus)(code == 0 ? 1000 : code), _closeReason, cts.Token).ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            // socket broken or slow: abort now
            _socket.Abort();
        }
    }
}
