namespace LanCamera.Transport;

/// <summary>Offset between two monotonic clocks: the heartbeat with the shortest round trip of the last ones is the
/// most exact, and old ones are dropped so that slow drift is followed.</summary>
internal sealed class ClockOffset
{
    private const int Window = 16;
    private readonly Queue<(long Offset, long RoundTrip)> _samples = new();
    private readonly object _gate = new();

    public long? Value { get { lock (_gate) return _samples.Count == 0 ? null : _samples.MinBy(s => s.RoundTrip).Offset; } }

    public void Record(long offset, long roundTrip)
    {
        lock (_gate)
        {
            _samples.Enqueue((offset, roundTrip));
            if (_samples.Count > Window) _samples.Dequeue();
        }
    }
}
