namespace Windlet.ProcessManagers.MarketPm;

/// <summary>
/// Since when the telemetry has been current without a break: its pulse fresh (within <c>PulseFresh</c>) and caught up on every
/// board read. A pulse stale or behind breaks it, and so does a board that could not be read (<see cref="Break"/>: the API down,
/// the nodes could not report through it either), so a node's silence counts only from when the readings could be trusted again.
/// </summary>
public sealed class TelemetryWatch(TimeSpan pulseFresh)
{
    private DateTime? _since;

    public DateTime? Observe(TelemetryPulse pulse, DateTime now)
    {
        var current = pulse is { CaughtUp: true, PulseAt: { } at } && (now - at).Duration() <= pulseFresh;
        _since = current ? _since ?? now : null;
        return _since;
    }

    public void Break() => _since = null;
}
