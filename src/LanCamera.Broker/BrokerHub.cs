using LanCamera.Broker.Client;

namespace LanCamera.Broker;

public sealed record BrokerStats(int Connections, int OnlineDevices, int PendingTotal, int DedupEntries);

/// <summary>
/// Routing core: online sessions, time-limited pending queues, duplicate suppression and
/// per-device rate limits. Payloads are opaque and never inspected or logged.
/// </summary>
internal sealed class BrokerHub
{
    private sealed record Pending(string From, string RequestId, byte[] Payload, DateTimeOffset ExpiresAt);

    private sealed class TokenBucket
    {
        public double Tokens;
        public DateTimeOffset Last;
    }

    private static readonly TimeSpan DedupWindow = TimeSpan.FromSeconds(BrokerProtocol.MaxTtlSeconds * 2);

    private readonly Lock _gate = new();
    private readonly Dictionary<string, BrokerSession> _online = new(StringComparer.Ordinal);
    private readonly Dictionary<string, LinkedList<Pending>> _pending = new(StringComparer.Ordinal);
    private readonly Dictionary<(string From, string RequestId), DateTimeOffset> _dedup = [];
    private readonly Queue<((string From, string RequestId) Key, DateTimeOffset Exp)> _dedupOrder = new();
    private readonly Dictionary<string, TokenBucket> _buckets = new(StringComparer.Ordinal);
    private readonly ILogger _log;
    private readonly TimeProvider _time;
    private int _pendingTotal;
    private int _connections;

    public BrokerHub(DeviceRegistry registry, BrokerLimits limits, TimeProvider time, ILogger log)
    {
        Registry = registry;
        Limits = limits;
        _time = time;
        _log = log;
    }

    public DeviceRegistry Registry { get; }
    public BrokerLimits Limits { get; }
    public DateTimeOffset Now => _time.GetUtcNow();

    public bool TryAcquireConnection()
    {
        if (Interlocked.Increment(ref _connections) > Limits.MaxConnections)
        {
            Interlocked.Decrement(ref _connections);
            return false;
        }
        return true;
    }

    public void ReleaseConnection() => Interlocked.Decrement(ref _connections);

    public BrokerStats GetStats()
    {
        lock (_gate)
        {
            return new BrokerStats(Volatile.Read(ref _connections), _online.Count, _pendingTotal, _dedup.Count);
        }
    }

    /// <summary>Makes the session the device's current one (closing an older one) and flushes pending items.</summary>
    public void Register(BrokerSession session)
    {
        var id = session.DeviceId!;
        BrokerSession? old;
        lock (_gate)
        {
            if (!Registry.IsAllowed(id))
            {
                // revoked between authentication and registration
                session.Close(BrokerCloseCodes.Revoked, BrokerReasons.Revoked);
                return;
            }
            _online.TryGetValue(id, out old);
            _online[id] = session;
            old?.Close(BrokerCloseCodes.Replaced, BrokerReasons.Replaced);
            session.TryEnqueue(new BrokerWireMessage
            {
                Type = BrokerMessageTypes.Welcome,
                DeviceId = id,
                ServerTime = Now.ToUnixTimeMilliseconds(),
                MaxPayloadBytes = BrokerProtocol.MaxPayloadBytes,
            });
            if (_pending.Remove(id, out var queue))
            {
                var now = Now;
                foreach (var p in queue)
                {
                    _pendingTotal--;
                    if (p.ExpiresAt <= now) continue;
                    session.TryEnqueue(new BrokerWireMessage
                    {
                        Type = BrokerMessageTypes.Deliver,
                        From = p.From,
                        RequestId = p.RequestId,
                        Payload = p.Payload,
                    });
                }
            }
        }
        if (old is not null)
        {
            _log.LogInformation("conn {Old} replaced by conn {New} device {Dev}", old.ConnectionId, session.ConnectionId, session.DeviceTag);
        }
    }

    public void Unregister(BrokerSession session)
    {
        if (session.DeviceId is null) return;
        lock (_gate)
        {
            if (_online.TryGetValue(session.DeviceId, out var cur) && ReferenceEquals(cur, session))
            {
                _online.Remove(session.DeviceId);
            }
        }
    }

    /// <summary>Validates and routes a <c>send</c>. Returns (accepted, ack status or error code).</summary>
    public (bool Ok, string Result) HandleSend(BrokerSession sender, BrokerWireMessage msg)
    {
        var from = sender.DeviceId!;
        var (ok, result) = HandleSendCore(from, msg);
        _log.LogDebug("conn {Conn} send result {Result}", sender.ConnectionId, result);
        return (ok, result);
    }

    private (bool Ok, string Result) HandleSendCore(string from, BrokerWireMessage msg)
    {
        var now = Now;
        lock (_gate)
        {
            if (!TakeToken(from, now)) return (false, BrokerReasons.RateLimited);
            if (!BrokerProtocol.IsValidRequestId(msg.RequestId)) return (false, BrokerReasons.BadRequest);
            if (!BrokerProtocol.IsValidDeviceId(msg.To)) return (false, BrokerReasons.InvalidRecipient);
            var to = msg.To!;
            var requestId = msg.RequestId!;
            if (string.Equals(to, from, StringComparison.Ordinal)) return (false, BrokerReasons.SelfRecipient);
            if (!Registry.IsAllowed(to)) return (false, BrokerReasons.RecipientNotAllowed);
            if (msg.TtlSeconds is not { } ttl || ttl < BrokerProtocol.MinTtlSeconds || ttl > BrokerProtocol.MaxTtlSeconds)
            {
                return (false, BrokerReasons.InvalidTtl);
            }
            if (msg.Payload is null) return (false, BrokerReasons.BadRequest);
            if (msg.Payload.Length > BrokerProtocol.MaxPayloadBytes) return (false, BrokerReasons.PayloadTooLarge);

            PurgeDedup(now);
            var key = (from, requestId);
            if (_dedup.ContainsKey(key)) return (false, BrokerReasons.DuplicateRequest);
            if (_dedup.Count >= Limits.MaxDedupEntries) return (false, BrokerReasons.ServerBusy);

            var deliver = new BrokerWireMessage
            {
                Type = BrokerMessageTypes.Deliver,
                From = from,
                RequestId = requestId,
                Payload = msg.Payload,
            };
            if (_online.TryGetValue(to, out var target))
            {
                if (target.TryEnqueue(deliver))
                {
                    AddDedup(key, now);
                    return (true, BrokerReasons.Delivered);
                }
                // recipient cannot keep up: drop the connection, keep the item pending for its TTL
                target.Close(BrokerCloseCodes.SlowConsumer, BrokerReasons.SlowConsumer);
                _online.Remove(to);
            }
            if (_pendingTotal >= Limits.MaxPendingTotal) return (false, BrokerReasons.ServerBusy);
            if (!_pending.TryGetValue(to, out var queue))
            {
                queue = new LinkedList<Pending>();
                _pending[to] = queue;
            }
            if (queue.Count >= Limits.MaxPendingPerDevice)
            {
                if (queue.Count == 0) _pending.Remove(to);
                return (false, BrokerReasons.QueueFull);
            }
            queue.AddLast(new Pending(from, requestId, msg.Payload, now.AddSeconds(ttl)));
            _pendingTotal++;
            AddDedup(key, now);
            return (true, BrokerReasons.Queued);
        }
    }

    /// <summary>Drops expired pending items (notifying online senders), stale dedup entries and idle buckets.</summary>
    public int Sweep()
    {
        var now = Now;
        var expired = 0;
        lock (_gate)
        {
            foreach (var (to, queue) in _pending.ToList())
            {
                var node = queue.First;
                while (node is not null)
                {
                    var next = node.Next;
                    if (node.Value.ExpiresAt <= now)
                    {
                        queue.Remove(node);
                        _pendingTotal--;
                        expired++;
                        if (_online.TryGetValue(node.Value.From, out var sender))
                        {
                            sender.TryEnqueue(new BrokerWireMessage { Type = BrokerMessageTypes.Expired, RequestId = node.Value.RequestId, To = to });
                        }
                    }
                    node = next;
                }
                if (queue.Count == 0) _pending.Remove(to);
            }
            PurgeDedup(now);
            foreach (var (id, b) in _buckets.ToList())
            {
                if (!_online.ContainsKey(id) && now - b.Last > TimeSpan.FromMinutes(5)) _buckets.Remove(id);
            }
        }
        if (expired > 0) _log.LogDebug("expired {Count} pending requests", expired);
        return expired;
    }

    /// <summary>Closes the device's connection and discards everything queued to or from it.</summary>
    public (int ClosedSessions, int DroppedPending) Evict(string deviceId)
    {
        var closed = 0;
        var dropped = 0;
        lock (_gate)
        {
            if (_online.Remove(deviceId, out var s))
            {
                s.Close(BrokerCloseCodes.Revoked, BrokerReasons.Revoked);
                closed++;
            }
            if (_pending.Remove(deviceId, out var q))
            {
                dropped += q.Count;
                _pendingTotal -= q.Count;
            }
            foreach (var (to, queue) in _pending.ToList())
            {
                var node = queue.First;
                while (node is not null)
                {
                    var next = node.Next;
                    if (node.Value.From == deviceId)
                    {
                        queue.Remove(node);
                        _pendingTotal--;
                        dropped++;
                    }
                    node = next;
                }
                if (queue.Count == 0) _pending.Remove(to);
            }
        }
        _log.LogInformation("device {Dev} evicted: closed {Closed} sessions, dropped {Dropped} pending", deviceId[..8], closed, dropped);
        return (closed, dropped);
    }

    public void CloseAll(int code, string reason)
    {
        lock (_gate)
        {
            foreach (var s in _online.Values) s.Close(code, reason);
            _online.Clear();
        }
    }

    private bool TakeToken(string deviceId, DateTimeOffset now)
    {
        if (!_buckets.TryGetValue(deviceId, out var b))
        {
            b = new TokenBucket { Tokens = Limits.RateBurst, Last = now };
            _buckets[deviceId] = b;
        }
        var elapsed = (now - b.Last).TotalSeconds;
        if (elapsed > 0)
        {
            b.Tokens = Math.Min(Limits.RateBurst, b.Tokens + elapsed * Limits.RatePerSecond);
            b.Last = now;
        }
        if (b.Tokens < 1) return false;
        b.Tokens -= 1;
        return true;
    }

    private void AddDedup((string, string) key, DateTimeOffset now)
    {
        var exp = now + DedupWindow;
        _dedup[key] = exp;
        _dedupOrder.Enqueue((key, exp));
    }

    private void PurgeDedup(DateTimeOffset now)
    {
        while (_dedupOrder.TryPeek(out var e) && e.Exp <= now)
        {
            _dedupOrder.Dequeue();
            if (_dedup.TryGetValue(e.Key, out var cur) && cur == e.Exp) _dedup.Remove(e.Key);
        }
    }
}
