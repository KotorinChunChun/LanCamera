using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LanCamera.Transport;

/// <summary>
/// Test-only network impairment applied inside the send path of a <see cref="MediaSocket"/> (no OS settings are touched).
/// Per-packet delay is <see cref="Delay"/> + uniform(0, <see cref="Jitter"/>); order is preserved unless
/// <see cref="AllowReordering"/> is set.
/// </summary>
public sealed record ImpairmentOptions
{
    /// <summary>Probability (0..1) that a datagram is dropped.</summary>
    public double LossRate { get; init; }

    public TimeSpan Delay { get; init; }

    public TimeSpan Jitter { get; init; }

    /// <summary>Bottleneck rate in kbit/s (0 = unlimited). Excess queueing beyond <see cref="MaxQueueDelay"/> is tail-dropped.</summary>
    public int BandwidthKbps { get; init; }

    public TimeSpan MaxQueueDelay { get; init; } = TimeSpan.FromMilliseconds(300);

    /// <summary>Drop everything (link down).</summary>
    public bool Blackout { get; init; }

    public bool AllowReordering { get; init; }

    public int Seed { get; init; } = 1;
}

/// <summary>Counters of a <see cref="MediaSocket"/>.</summary>
public readonly record struct MediaSocketStats(long DatagramsReceived, long UnknownStream, long NonLoopbackDropped, long Malformed, long DatagramsSent, long ImpairmentDropped, long SendErrors);

internal interface IMediaEndpoint
{
    void OnDatagram(ReadOnlySpan<byte> datagram, SocketAddress from, long timestamp);
}

/// <summary>
/// One UDP socket shared by many media streams (demultiplexed by SSRC). Owns a high-resolution scheduler thread
/// used for pacing and feedback timers.
/// </summary>
public sealed class MediaSocket : IDisposable
{
    private const int SioUdpConnReset = -1744830452;
    private readonly Socket _socket;
    private readonly bool _loopbackOnly;
    private readonly ILogger _logger;
    private readonly Thread _receiveThread;
    private readonly ConcurrentDictionary<uint, IMediaEndpoint> _receivers = new();
    private readonly ConcurrentDictionary<uint, IMediaEndpoint> _senders = new();
    private readonly object _impairmentGate = new();
    private ImpairmentOptions? _impairment;
    private ImpairmentOptions? _impairmentStateFor;
    private Random _impairmentRandom = new(1);
    private long _bottleneckFree;
    private long _lastDue;
    private long _received, _unknown, _nonLoopback, _malformed, _sent, _impairmentDropped, _sendErrors;
    private volatile bool _disposed;

    public MediaSocket(IPEndPoint bind, bool loopbackOnly) : this(bind, loopbackOnly, null)
    {
    }

    public MediaSocket(IPEndPoint bind, bool loopbackOnly, ILogger? logger)
    {
        ArgumentNullException.ThrowIfNull(bind);
        if (loopbackOnly && !IPAddress.IsLoopback(bind.Address))
        {
            throw new ArgumentException("LoopbackOnly requires a loopback bind address.", nameof(bind));
        }
        _loopbackOnly = loopbackOnly;
        _logger = logger ?? NullLogger.Instance;
        _socket = new Socket(bind.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            _socket.IOControl(SioUdpConnReset, [0, 0, 0, 0], null);
            _socket.ReceiveBufferSize = 8 * 1024 * 1024;
            _socket.SendBufferSize = 4 * 1024 * 1024;
            _socket.ExclusiveAddressUse = true;
            _socket.Bind(bind);
        }
        catch
        {
            _socket.Dispose();
            throw;
        }
        LocalEndPoint = (IPEndPoint)_socket.LocalEndPoint!;
        Scheduler = new PreciseScheduler("LanCamera media timer", TimeSpan.FromMilliseconds(Environment.ProcessorCount <= 2 ? 4 : 2));
        Scheduler.Error += ex => _logger.LogError(ex, "Media timer callback failed");
        _receiveThread = new Thread(ReceiveLoop) { IsBackground = true, Name = "LanCamera media receive", Priority = ThreadPriority.AboveNormal };
        _receiveThread.Start();
    }

    public IPEndPoint LocalEndPoint { get; }

    internal delegate bool ForeignHandler(ReadOnlySpan<byte> datagram, SocketAddress from);

    /// <summary>Datagrams that are not of this protocol are shown to it first (<see cref="IceRelay"/>); the first byte tells them apart.</summary>
    internal volatile ForeignHandler? Foreign;

    internal void SendForeign(byte[] datagram, SocketAddress remote) => SendNow(datagram, remote);

    /// <summary>Test-only impairment of everything sent from this socket. Null = none.</summary>
    public ImpairmentOptions? SendImpairment
    {
        get => Volatile.Read(ref _impairment);
        set => Volatile.Write(ref _impairment, value);
    }

    public MediaSocketStats Stats => new(
        Interlocked.Read(ref _received), Interlocked.Read(ref _unknown), Interlocked.Read(ref _nonLoopback), Interlocked.Read(ref _malformed),
        Interlocked.Read(ref _sent), Interlocked.Read(ref _impairmentDropped), Interlocked.Read(ref _sendErrors));

    internal PreciseScheduler Scheduler { get; }

    internal ILogger Logger => _logger;

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _socket.Dispose();
        _receiveThread.Join(TimeSpan.FromSeconds(2));
        Scheduler.Dispose();
    }

    internal SocketAddress ToSocketAddress(IPEndPoint endPoint)
    {
        if (endPoint.AddressFamily != _socket.AddressFamily)
        {
            throw new ArgumentException("The remote address family does not match the socket.", nameof(endPoint));
        }
        return endPoint.Serialize();
    }

    internal void RegisterReceiver(uint ssrc, IMediaEndpoint endpoint)
    {
        if (!_receivers.TryAdd(ssrc, endpoint))
        {
            throw new InvalidOperationException("A receiver for this SSRC already exists on the socket.");
        }
    }

    internal void RegisterSender(uint ssrc, IMediaEndpoint endpoint)
    {
        if (!_senders.TryAdd(ssrc, endpoint))
        {
            throw new InvalidOperationException("A sender for this SSRC already exists on the socket.");
        }
    }

    internal void Unregister(uint ssrc, IMediaEndpoint endpoint)
    {
        _receivers.TryRemove(new KeyValuePair<uint, IMediaEndpoint>(ssrc, endpoint));
        _senders.TryRemove(new KeyValuePair<uint, IMediaEndpoint>(ssrc, endpoint));
    }

    /// <summary>Sends a datagram (the array must not be modified afterwards), applying the impairment if configured.</summary>
    internal void Send(byte[] datagram, SocketAddress remote)
    {
        if (_disposed)
        {
            return;
        }
        var impairment = SendImpairment;
        if (impairment is null)
        {
            SendNow(datagram, remote);
            return;
        }
        if (impairment.Blackout)
        {
            Interlocked.Increment(ref _impairmentDropped);
            return;
        }
        long due;
        var now = Stopwatch.GetTimestamp();
        lock (_impairmentGate)
        {
            if (!ReferenceEquals(_impairmentStateFor, impairment))
            {
                _impairmentStateFor = impairment;
                _impairmentRandom = new Random(impairment.Seed);
                _bottleneckFree = now;
                _lastDue = now;
            }
            if (impairment.LossRate > 0 && _impairmentRandom.NextDouble() < impairment.LossRate)
            {
                Interlocked.Increment(ref _impairmentDropped);
                return;
            }
            var depart = now;
            if (impairment.BandwidthKbps > 0)
            {
                depart = Math.Max(now, _bottleneckFree);
                if (depart - now > ToTicks(impairment.MaxQueueDelay))
                {
                    Interlocked.Increment(ref _impairmentDropped);
                    return;
                }
                var bits = (datagram.Length + 28) * 8L;
                _bottleneckFree = depart + bits * Stopwatch.Frequency / (impairment.BandwidthKbps * 1000L);
            }
            due = depart + ToTicks(impairment.Delay) + (long)(_impairmentRandom.NextDouble() * ToTicks(impairment.Jitter));
            if (!impairment.AllowReordering)
            {
                due = Math.Max(due, _lastDue);
                _lastDue = due;
            }
        }
        if (due <= now)
        {
            SendNow(datagram, remote);
        }
        else
        {
            Scheduler.Schedule(due, () => SendNow(datagram, remote));
        }
    }

    internal static long ToTicks(TimeSpan span) => (long)(span.TotalSeconds * Stopwatch.Frequency);

    private void SendNow(byte[] datagram, SocketAddress remote)
    {
        if (_disposed)
        {
            return;
        }
        try
        {
            _socket.SendTo(datagram, SocketFlags.None, remote);
            Interlocked.Increment(ref _sent);
        }
        catch (SocketException)
        {
            Interlocked.Increment(ref _sendErrors);
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void ReceiveLoop()
    {
        var buffer = new byte[2048];
        var from = new SocketAddress(_socket.AddressFamily);
        while (!_disposed)
        {
            int length;
            try
            {
                length = _socket.ReceiveFrom(buffer, SocketFlags.None, from);
            }
            catch (SocketException ex)
            {
                if (_disposed)
                {
                    return;
                }
                if (ex.SocketErrorCode is SocketError.MessageSize or SocketError.ConnectionReset)
                {
                    Interlocked.Increment(ref _malformed);
                    continue;
                }
                _logger.LogWarning("Media receive failed: {Error}", ex.SocketErrorCode);
                continue;
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            // STUN (0, 1) and DTLS (20 to 63) of the connections that are passed on. Own datagrams begin with 0x11 to 0x13.
            if (length > 0 && buffer[0] is <= 1 or >= 20 and <= 63 && Foreign is { } foreign && (!_loopbackOnly || IsLoopback(from)))
            {
                try { if (foreign(buffer.AsSpan(0, length), from)) continue; }
                catch (Exception ex) { _logger.LogError(ex, "Foreign datagram handler failed"); }
            }
            if (length > MediaWire.MaxDatagram)
            {
                // Larger than any datagram we send: drop before parsing or decryption.
                Interlocked.Increment(ref _malformed);
                continue;
            }
            var timestamp = Stopwatch.GetTimestamp();
            Interlocked.Increment(ref _received);
            if (_loopbackOnly && !IsLoopback(from))
            {
                Interlocked.Increment(ref _nonLoopback);
                continue;
            }
            if (length < MediaWire.ControlHeaderSize + MediaWire.TagSize || (buffer[0] >> 4) != MediaWire.Version)
            {
                Interlocked.Increment(ref _malformed);
                continue;
            }
            var type = (byte)(buffer[0] & 0x0F);
            var ssrc = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(buffer.AsSpan(4));
            var map = type == MediaWire.TypeFeedback ? _senders : _receivers;
            if (type is not (MediaWire.TypeMedia or MediaWire.TypeSenderReport or MediaWire.TypeFeedback) || !map.TryGetValue(ssrc, out var endpoint))
            {
                Interlocked.Increment(ref _unknown);
                continue;
            }
            try
            {
                endpoint.OnDatagram(buffer.AsSpan(0, length), from, timestamp);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Media datagram handler failed");
            }
        }
    }

    private bool IsLoopback(SocketAddress address)
    {
        var span = address.Buffer.Span;
        if (_socket.AddressFamily == AddressFamily.InterNetwork)
        {
            return span[4] == 127;
        }
        // sockaddr_in6: address at offset 8. ::1 or IPv4-mapped 127/8.
        var addr = span.Slice(8, 16);
        if (addr[..15].IndexOfAnyExcept((byte)0) < 0 && addr[15] == 1)
        {
            return true;
        }
        return addr[..10].IndexOfAnyExcept((byte)0) < 0 && addr[10] == 0xFF && addr[11] == 0xFF && addr[12] == 127;
    }
}
