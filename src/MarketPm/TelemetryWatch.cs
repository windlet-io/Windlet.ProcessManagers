namespace Windlet.ProcessManagers.MarketPm;

/// <summary>
/// Since when the readings have reached market-pm without a break: the edge's pulse fresh (within <c>PulseFresh</c>) on every
/// look, market-pm's queue on the readings exchange live, and its state aligned. A pulse stale breaks it (the edge down: the
/// nodes could not report through it either), and so do the queue dropping and the state not aligned (<see cref="Break"/>: a
/// reading sent meanwhile is gone, or its node not known yet), so a node's silence counts only from when the readings could be
/// trusted again.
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
