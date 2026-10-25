namespace Windlet.ProcessManagers.MarketPm;

/// <summary>
/// What market-pm sent and its state does not show yet. A command is not sent again within the resend window (its event comes a
/// moment after the send); one the API did not take is held for the retry window, so a send that fails is tried again then and
/// not on every reading in between. A placement holds its device and its order until the state shows the order placed or gone,
/// or the window passes, so no two orders are placed on one device before the placement's event arrives.
/// <see cref="NextExpiry"/> is when one of them lapses, so the loop decides again then.
/// </summary>
public sealed class DispatchLedger(TimeSpan resend, TimeSpan retry)
{
    private readonly Dictionary<string, DateTime> _until = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Placement> _placing = new(StringComparer.Ordinal);

    public DispatchLedger(TimeSpan resend) : this(resend, resend) { }

    public IReadOnlyCollection<Placement> InFlight => _placing.Values;

    /// <summary>Forgets what the state now shows, and what has lapsed.</summary>
    public void Align(Board board, DateTime now)
    {
        foreach (var id in _until.Where(s => now >= s.Value).Select(s => s.Key).ToList()) _until.Remove(id);
        var queued = board.Orders.Where(o => !o.Placed).Select(o => o.Order).ToHashSet(StringComparer.Ordinal);
        foreach (var order in _placing.Values.Where(p => now - p.SentAt >= resend || !queued.Contains(p.Order)).Select(p => p.Order).ToList())
            _placing.Remove(order);
    }

    public bool SentRecently(MarketCommand command) => _until.ContainsKey(command.Id);

    public void Sent(MarketCommand command, DateTime now)
    {
        _until[command.Id] = now + resend;
        if (command.Schema == "place-job")
            _placing[command.Order!] = new Placement(command.Order!, command.Data["NodeId"]!.GetValue<string>(), command.Data["Device"]!.GetValue<string>(), now);
    }

    /// <summary>The API did not take it: not sent again before the retry window passes.</summary>
    public void Failed(MarketCommand command, DateTime now) => _until[command.Id] = now + retry;

    /// <summary>When the first command held or placement in flight lapses; null with none.</summary>
    public DateTime? NextExpiry()
    {
        DateTime? next = null;
        foreach (var at in _until.Values.Concat(_placing.Values.Select(p => p.SentAt + resend)))
            if (next is null || at < next) next = at;
        return next;
    }
}
