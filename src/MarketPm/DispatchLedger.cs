namespace Windlet.ProcessManagers.MarketPm;

/// <summary>
/// What market-pm sent and its state does not show yet. A command being sent is not sent again until the API answers. A
/// command the API took is not sent again within the resend window (its event comes a moment after the send); one the API did
/// not take is held for the retry window, doubled on each failure in a row up to <see cref="LongestRetry"/>, so a send that keeps
/// failing (an order the market does not know) is asked less and less often, and never on every reading in between. A placement
/// holds its device and its order from the moment it is sent until the state shows the order placed or gone, or the window passes
/// after the API took it, so no two orders are placed on one device before the placement's event arrives.
/// <see cref="NextExpiry"/> is when one of them lapses, so the loop decides again then.
/// </summary>
public sealed class DispatchLedger(TimeSpan resend, TimeSpan retry)
{
    /// <summary>The longest a command the API keeps refusing is held before it is tried again.</summary>
    public static readonly TimeSpan LongestRetry = TimeSpan.FromHours(1);

    private readonly Dictionary<string, DateTime> _until = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Placement> _placing = new(StringComparer.Ordinal);
    private readonly Dictionary<string, MarketCommand> _sending = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (int Count, DateTime At)> _failures = new(StringComparer.Ordinal);

    public DispatchLedger(TimeSpan resend) : this(resend, resend) { }

    public IReadOnlyCollection<Placement> InFlight => _placing.Values;

    /// <summary>Forgets what the state now shows, and what has lapsed.</summary>
    public void Align(Board board, DateTime now)
    {
        Lapse(now);
        var queued = board.Orders.Where(o => !o.Placed).ToDictionary(o => o.Order, StringComparer.Ordinal);
        // A placement on a node the order has since been taken off (an earlier attempt's, answered late) holds nothing.
        foreach (var order in _placing.Values.Where(p => (!Sending(p) && (now - p.SentAt >= resend || !queued.ContainsKey(p.Order)))
                     || (queued.TryGetValue(p.Order, out var q) && q.Tried(p.NodeId))).Select(p => p.Order).ToList())
            _placing.Remove(order);
    }

    /// <summary>Forgets what has lapsed.</summary>
    public void Lapse(DateTime now)
    {
        foreach (var id in _until.Where(s => now >= s.Value).Select(s => s.Key).ToList()) _until.Remove(id);
        foreach (var id in _failures.Where(f => now - f.Value.At >= LongestRetry + LongestRetry).Select(f => f.Key).ToList()) _failures.Remove(id);
    }

    public bool SentRecently(MarketCommand command) => _until.ContainsKey(command.Id) || _sending.ContainsKey(command.Id);

    /// <summary>Handed to the API, its answer not heard yet: a placement holds its device from now.</summary>
    public void Sending(MarketCommand command, DateTime now)
    {
        _sending[command.Id] = command;
        Place(command, now);
    }

    /// <summary>The API took it.</summary>
    public void Sent(MarketCommand command, DateTime now)
    {
        _sending.Remove(command.Id);
        _failures.Remove(command.Id);
        _until[command.Id] = now + resend;
        Place(command, now);
    }

    /// <summary>The API did not take it: not sent again before the retry window, doubled on each failure in a row, passes.</summary>
    public void Failed(MarketCommand command, DateTime now)
    {
        _sending.Remove(command.Id);
        if (command.Schema == "place-job") _placing.Remove(command.Order!);
        var count = _failures.TryGetValue(command.Id, out var failed) ? failed.Count + 1 : 1;
        _failures[command.Id] = (count, now);
        _until[command.Id] = now + RetryAfter(count);
    }

    /// <summary>When the first command held or placement in flight lapses; null with none. A send not answered yet lapses when its answer comes.</summary>
    public DateTime? NextExpiry()
    {
        DateTime? next = null;
        foreach (var at in _until.Values.Concat(_placing.Values.Where(p => !Sending(p)).Select(p => p.SentAt + resend)))
            if (next is null || at < next) next = at;
        return next;
    }

    private TimeSpan RetryAfter(int failures)
    {
        var wait = retry;
        for (var i = 1; i < failures && wait < LongestRetry; i++) wait += wait;
        return wait < LongestRetry ? wait : LongestRetry;
    }

    private void Place(MarketCommand command, DateTime now)
    {
        if (command.Schema == "place-job")
            _placing[command.Order!] = new Placement(command.Order!, command.Data["NodeId"]!.GetValue<string>(), command.Data["Device"]!.GetValue<string>(), now);
    }

    private bool Sending(Placement placement) => _sending.Values.Any(c => c.Schema == "place-job" && c.Order == placement.Order);
}
