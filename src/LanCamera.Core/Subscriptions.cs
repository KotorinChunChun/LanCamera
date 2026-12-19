namespace LanCamera.Core;

public enum SubscribeStatus
{
    Created,
    Replaced,
    RejectedSelf,
    RejectedUnknownInput,
    RejectedNotSendable,
    RejectedNotPermitted,
    RejectedLimit,
}

public sealed record SubscribeResult(SubscribeStatus Status, Subscription? Subscription, string Reason)
{
    public bool Ok => Status is SubscribeStatus.Created or SubscribeStatus.Replaced;
}

/// <summary>An active delivery of one local input to one subscriber. Generation increases on each re-subscribe.</summary>
public sealed record Subscription(string SubscriberDeviceId, string CameraKey, long Generation, string Quality, DateTimeOffset CreatedAt);

/// <summary>
/// Publisher-side registry of who receives which local input.
/// Invariants (security doc S02/S04): at most one active subscription per (subscriber, input);
/// re-subscribing bumps the generation and invalidates the old one; self-subscription is rejected;
/// only inputs that pass <see cref="SendPolicy"/> can be subscribed.
/// </summary>
public sealed class SubscriptionRegistry
{
    private readonly object _gate = new();
    private readonly Dictionary<(string Sub, string Key), Subscription> _active = [];
    private readonly string _selfDeviceId;
    private readonly int _maxPerSubscriber;
    private long _generation;

    public SubscriptionRegistry(string selfDeviceId, int maxPerSubscriber = 16)
    {
        ArgumentException.ThrowIfNullOrEmpty(selfDeviceId);
        _selfDeviceId = selfDeviceId;
        _maxPerSubscriber = maxPerSubscriber;
    }

    public event Action<Subscription>? Ended;

    public SubscribeResult Subscribe(string subscriberDeviceId, string cameraKey, string quality,
        Func<string, SendDecision?> sendableCheck, bool subscriberPermitted, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(sendableCheck);
        if (string.Equals(subscriberDeviceId, _selfDeviceId, StringComparison.OrdinalIgnoreCase))
            return new(SubscribeStatus.RejectedSelf, null, "self-subscription");
        if (!subscriberPermitted) return new(SubscribeStatus.RejectedNotPermitted, null, "not-permitted");
        var decision = sendableCheck(cameraKey);
        if (decision is null) return new(SubscribeStatus.RejectedUnknownInput, null, "unknown-input");
        if (!decision.Allowed) return new(SubscribeStatus.RejectedNotSendable, null, decision.Reason);

        Subscription? replaced;
        Subscription created;
        lock (_gate)
        {
            _active.TryGetValue((subscriberDeviceId, cameraKey), out replaced);
            if (replaced is null && _active.Keys.Count(k => k.Sub == subscriberDeviceId) >= _maxPerSubscriber)
                return new(SubscribeStatus.RejectedLimit, null, "limit");
            created = new Subscription(subscriberDeviceId, cameraKey, ++_generation, quality, now);
            _active[(subscriberDeviceId, cameraKey)] = created;
        }
        if (replaced is not null) Ended?.Invoke(replaced);
        return new(replaced is null ? SubscribeStatus.Created : SubscribeStatus.Replaced, created, "ok");
    }

    public bool Unsubscribe(string subscriberDeviceId, string cameraKey, long? generation = null)
    {
        Subscription? removed = null;
        lock (_gate)
        {
            if (_active.TryGetValue((subscriberDeviceId, cameraKey), out var s) && (generation is null || s.Generation == generation))
            {
                _active.Remove((subscriberDeviceId, cameraKey));
                removed = s;
            }
        }
        if (removed is not null) Ended?.Invoke(removed);
        return removed is not null;
    }

    /// <summary>Ends every subscription of a subscriber (disconnect, revoke).</summary>
    public int RemoveSubscriber(string subscriberDeviceId)
    {
        List<Subscription> removed;
        lock (_gate)
        {
            removed = _active.Where(kv => kv.Key.Sub == subscriberDeviceId).Select(kv => kv.Value).ToList();
            foreach (var s in removed) _active.Remove((s.SubscriberDeviceId, s.CameraKey));
        }
        foreach (var s in removed) Ended?.Invoke(s);
        return removed.Count;
    }

    /// <summary>Ends every subscription of an input (camera removed, sending disallowed).</summary>
    public int RemoveInput(string cameraKey)
    {
        List<Subscription> removed;
        lock (_gate)
        {
            removed = _active.Where(kv => kv.Key.Key == cameraKey).Select(kv => kv.Value).ToList();
            foreach (var s in removed) _active.Remove((s.SubscriberDeviceId, s.CameraKey));
        }
        foreach (var s in removed) Ended?.Invoke(s);
        return removed.Count;
    }

    public bool IsCurrent(string subscriberDeviceId, string cameraKey, long generation)
    {
        lock (_gate) return _active.TryGetValue((subscriberDeviceId, cameraKey), out var s) && s.Generation == generation;
    }

    public IReadOnlyList<Subscription> Snapshot()
    {
        lock (_gate) return [.. _active.Values];
    }

    public int Count
    {
        get { lock (_gate) return _active.Count; }
    }
}
