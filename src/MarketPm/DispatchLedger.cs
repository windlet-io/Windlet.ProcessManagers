namespace Windlet.ProcessManagers.MarketPm;

/// <summary>
/// What market-pm sent and the board does not show yet. A command is not sent again within the resend window (the board lags the
/// store by a moment); past it, the next tick is the retry. A placement holds its device and its order until the board shows the
/// order placed or gone, or the window passes, so no two orders are placed on one device while the read model catches up.
/// </summary>
public sealed class DispatchLedger(TimeSpan resend)
{
    private readonly Dictionary<string, DateTime> _sent = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Placement> _placing = new(StringComparer.Ordinal);

    public IReadOnlyCollection<Placement> InFlight => _placing.Values;

    /// <summary>Forgets what the board now shows, and what is older than the window.</summary>
    public void Align(Board board, DateTime now)
    {
        foreach (var id in _sent.Where(s => now - s.Value >= resend).Select(s => s.Key).ToList()) _sent.Remove(id);
        var queued = board.Orders.Where(o => !o.Placed).Select(o => o.Order).ToHashSet(StringComparer.Ordinal);
        foreach (var order in _placing.Values.Where(p => now - p.SentAt >= resend || !queued.Contains(p.Order)).Select(p => p.Order).ToList())
            _placing.Remove(order);
    }

    public bool SentRecently(MarketCommand command) => _sent.ContainsKey(command.Id);

    public void Sent(MarketCommand command, DateTime now)
    {
        _sent[command.Id] = now;
        if (command.Schema == "place-job")
            _placing[command.Order!] = new Placement(command.Order!, command.Data["NodeId"]!.GetValue<string>(), command.Data["Device"]!.GetValue<string>(), now);
    }
}
