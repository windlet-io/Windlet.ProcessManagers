namespace Windlet.ProcessManagers.MarketPm;

/// <summary>
/// When the clock alone could change what <see cref="MarketDecisions"/> decides, with no event or reading in between: the first
/// moment after now a node up falls silent past the bound (once the readings have been trusted for the whole bound), a queued
/// order's wait ends, a job outlives its deadline or a stop its grace, a placed order passes its fetch bound or a pending output its upload bound. Pure. Between two of them nothing is due, so market-pm
/// sleeps until the first, and an event or a reading wakes it sooner.
/// </summary>
public static class MarketTimes
{
    /// <summary>Past a bound, not on it: the decisions compare strictly.</summary>
    private static readonly TimeSpan Past = TimeSpan.FromMilliseconds(1);

    public static DateTime? NextDue(Board board, DateTime now, DateTime? trustedSince, MarketRules rules)
    {
        DateTime? next = null;
        void Due(DateTime at)
        {
            if (at > now && (next is null || at < next)) next = at;
        }

        if (trustedSince is { } since)
            foreach (var node in board.Nodes.Where(n => n.IsUp))
            {
                var silent = node.HeardAt is { } heard ? heard + rules.NodeSilence + Past : now;
                var trusted = since + rules.NodeSilence;
                Due(silent > trusted ? silent : trusted);
            }

        foreach (var order in board.Orders)
        {
            if (!order.Placed)
                Due(order.WaitingSince + (order.DeadlineSeconds is { } wait ? TimeSpan.FromSeconds(wait) : rules.QueueWait));
            else if (order.StoppingSince is { } stopping)
                Due(stopping + rules.StopGrace + Past);
            else if (order.StartedAt is { } started && order.DeadlineSeconds is { } deadline)
                Due(started + TimeSpan.FromSeconds(deadline) + Past);
            if (order.Placed && order.StartedAt is null && order.StoppingSince is null && order.PlacedAt is { } placedAt)
                Due(placedAt + TimeSpan.FromSeconds(board.InputSeconds ?? MarketDecisions.DefaultInputSeconds) + Past);
        }
        foreach (var output in board.Outputs ?? [])
            Due(output.EndedAt + TimeSpan.FromSeconds(board.OutputSeconds ?? MarketDecisions.DefaultOutputSeconds) + Past);
        return next;
    }
}
