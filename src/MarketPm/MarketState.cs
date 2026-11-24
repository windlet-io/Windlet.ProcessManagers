using System.Text.Json.Nodes;

namespace Windlet.ProcessManagers.MarketPm;

/// <summary>
/// What market-pm supervises, its own process state: every live order and every node, as the board said at the alignment and
/// as the market's events and the nodes' readings changed it since. Pure: an alignment loads it, a change or a reading folds
/// into it, and <see cref="Snapshot"/> is the board <see cref="MarketDecisions"/> decides on.
/// <list type="bullet">
/// <item>Every fold is a set, never a toggle, so an event folded twice (the alignment's board already showed it, and the
/// subscription delivered it again) leaves what once did; an order's queuing never undoes its placement.</item>
/// <item>An order or node that ended or was deleted is remembered for <see cref="GoneFor"/>, so an alignment's board that
/// still shows it does not bring it back.</item>
/// <item>A node keeps the latest of its readings across an alignment: the board's come from the telemetry's index, which may
/// be behind what market-pm's own queue delivered.</item>
/// <item>A node's free-since (<see cref="BoardNode.FreeSince"/>, spec#333) is market-pm's own and on no board: the moment the last order left it
/// (ended, requeued off it, deleted), or it came up, or it was opened, whichever is latest. Market-pm does not know how long a node was free before
/// it watched, so a node first seen at an alignment counts from that alignment, and every node counts again from a subscription confirmed after
/// a gap (<see cref="Watch"/>): an order placed and ended while it was not subscribed is on no board. It is kept across an alignment, as the
/// readings are, and goes with the node when it is deleted.</item>
/// </list>
/// </summary>
public sealed class MarketState
{
    public static readonly TimeSpan GoneFor = TimeSpan.FromMinutes(10);

    private readonly Dictionary<string, BoardOrder> _orders = new(StringComparer.Ordinal);
    private readonly Dictionary<string, BoardNode> _nodes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTime> _gone = new(StringComparer.Ordinal);
    private readonly Dictionary<string, BoardOutput> _outputs = new(StringComparer.Ordinal);
    private int? _inputSeconds, _outputSeconds;
    private bool _ownNodesOnly;
    private int? _idleNoticeSeconds;

    public int Orders => _orders.Count;
    public int Nodes => _nodes.Count;

    /// <summary>
    /// The board as an alignment read it, in place of what was supervised; what ended since is still gone, and a node heard
    /// later than the board says keeps its latest readings.
    /// </summary>
    public void Load(Board board, DateTime now)
    {
        Forget(now);
        var heard = _nodes.Values.Where(n => n.HeardAt is not null).ToDictionary(n => n.NodeId, StringComparer.Ordinal);
        var free = _nodes.Values.Where(n => n.FreeSince is not null).ToDictionary(n => n.NodeId, n => n.FreeSince, StringComparer.Ordinal);
        var left = _nodes.Values.Where(n => n.OrderLeftAt is not null).ToDictionary(n => n.NodeId, n => n.OrderLeftAt, StringComparer.Ordinal);
        var mail = _nodes.Values.Where(n => n.Mail is not null || n.MailDoneSince is not null).ToDictionary(n => n.NodeId, n => (n.Mail, n.MailDoneSince), StringComparer.Ordinal);
        var wasIdle = _nodes.Values.Where(n => n.IdleSince is not null).Select(n => n.NodeId).ToHashSet(StringComparer.Ordinal);
        _orders.Clear();
        _nodes.Clear();
        _outputs.Clear();
        foreach (var output in (board.Outputs ?? []).Where(o => !_gone.ContainsKey(OutputKey(o.Order)))) _outputs[output.Order] = output;
        _inputSeconds = board.InputSeconds;
        _outputSeconds = board.OutputSeconds;
        _ownNodesOnly = board.OwnNodesOnly;
        _idleNoticeSeconds = board.IdleNoticeSeconds;
        foreach (var order in board.Orders.Where(o => !_gone.ContainsKey(o.Order))) _orders.TryAdd(order.Order, order);
        foreach (var node in board.Nodes.Where(n => !_gone.ContainsKey(n.NodeId)))
        {
            var read = heard.TryGetValue(node.NodeId, out var was) && (node.HeardAt is null || was.HeardAt > node.HeardAt)
                ? node with { HeardAt = was.HeardAt, Devices = was.Devices, HostMemoryBytes = was.HostMemoryBytes, FreeDiskBytes = was.FreeDiskBytes, ImageBoundBytes = was.ImageBoundBytes, Draining = was.Draining, Held = was.Held, JobNetwork = was.JobNetwork, JobPort = was.JobPort, JobLand = was.JobLand, ImageRoomBytes = was.ImageRoomBytes, DownloadBytesPerSecond = was.DownloadBytesPerSecond }
                : node;
            // The idle stretch told is the board's; free-since is on no board: what market-pm saw, else this read, when it started watching.
            // A node the board says idle has been free since then at least: counting it from this read would read as an order since.
            // A stretch held here that the board no longer names ended unseen (lost or closed and back, in a gap): the node counts from this read,
            // never from the since of the stretch that ended, which the market would take for that stretch told again.
            var endedUnseen = wasIdle.Contains(node.NodeId) && node.IdleSince is null;
            _nodes[node.NodeId] = read with { FreeSince = endedUnseen ? now : free.GetValueOrDefault(node.NodeId) ?? node.IdleSince ?? now, OrderLeftAt = left.GetValueOrDefault(node.NodeId), Mail = mail.GetValueOrDefault(node.NodeId).Mail, MailDoneSince = mail.GetValueOrDefault(node.NodeId).MailDoneSince };
        }
    }

    /// <summary>
    /// The store subscription is confirmed after a gap: an order placed and ended meanwhile was seen by nobody here, so every node's
    /// free-since counts from now, never from before the gap. With nothing supervised yet (the start), nothing.
    /// </summary>
    public void Watch(DateTime now)
    {
        // A node told idle keeps its stretch: an order that came and went unseen leaves it idle from before, which the next order ends.
        foreach (var node in _nodes.Values.Where(n => n.FreeSince is not null && n.IdleSince is null).ToList()) _nodes[node.NodeId] = node with { FreeSince = now };
    }

    /// <summary>One of the market's events folded in; false when it changed nothing supervised.</summary>
    public bool Apply(MarketChange change, DateTime now)
    {
        switch (change)
        {
            case MarketChange.OrderQueued q:
                if (_gone.ContainsKey(q.Order.Order)) return false;
                return _orders.TryAdd(q.Order.Order, q.Order);
            case MarketChange.OrderPlaced p:
                // A placement on a node that failed the order is an earlier attempt's, replayed after the board showed it queued again.
                return Change(p.Order, o => o.Tried(p.NodeId) ? o : o with { NodeId = p.NodeId, Device = p.Device, PlacedAt = p.At ?? o.PlacedAt, DiskBytes = p.DiskBytes ?? o.DiskBytes });
            case MarketChange.OrderStarted s:
                return Change(s.Order, o => o.StartedAt is null ? o with { StartedAt = s.At } : o);
            case MarketChange.OrderStopping s:
                return Change(s.Order, o => o with { StoppingSince = s.Since });
            case MarketChange.OrderRequeued r:
                var failedOn = _orders.GetValueOrDefault(r.Order)?.NodeId;
                if (!Change(r.Order, o => o.Attempt > r.Attempt || (o.Attempt == r.Attempt && o.NodeId != r.NodeId) ? o : o with
                {
                    NodeId = null, Device = null, PlacedAt = null, StartedAt = null, StoppingSince = null, Attempt = r.Attempt, RequeuedAt = r.At,
                    TriedNodes = new HashSet<string>((o.TriedNodes ?? Enumerable.Empty<string>()).Append(r.NodeId), StringComparer.Ordinal)
                })) return false;
                Freed(failedOn, r.At);
                return true;
            case MarketChange.OrderEnded e:
                Gone(e.Order, now);
                if (_orders.TryGetValue(e.Order, out var ended))
                {
                    if (e.ExpectsOutput && ended.StartedAt is not null && ended.DiskBytes is not null && !_gone.ContainsKey(OutputKey(e.Order)))
                        _outputs[e.Order] = new BoardOutput(e.Order, ended.TenantId, now, ended.NodeId, ended.DiskBytes);
                    Freed(ended.NodeId, now);
                }
                return _orders.Remove(e.Order);
            case MarketChange.OutputSettled s:
                if (_gone.ContainsKey(OutputKey(s.Order))) return false;
                _gone[OutputKey(s.Order)] = now;
                return _outputs.Remove(s.Order);
            case MarketChange.NodeRegistered r:
                if (_nodes.TryGetValue(r.NodeId, out var known))
                    return Set(known with { TenantId = r.TenantId, Name = r.Name, HoldsKey = true });
                _gone.Remove(r.NodeId);
                _nodes[r.NodeId] = new BoardNode(r.NodeId, r.TenantId, r.Name, string.Empty, true, null, []);
                return true;
            case MarketChange.NodeState s:
                // Up from anything else, it is free from now; any other state ends its idle stretch, the market raising no event for that.
                return _nodes.TryGetValue(s.NodeId, out var n) && Set(s.State == BoardNode.Up
                    ? n with { State = s.State, FreeSince = n.IsUp ? n.FreeSince : now }
                    : n with { State = s.State, IdleSince = null });
            case MarketChange.NodeKey k:
                return _nodes.TryGetValue(k.NodeId, out var keyed) && Set(keyed with { HoldsKey = k.Holds });
            case MarketChange.NodeOnboarding o:
                if (_nodes.ContainsKey(o.NodeId)) return false;
                _gone.Remove(o.NodeId);
                _nodes[o.NodeId] = new BoardNode(o.NodeId, o.TenantId, o.Name, string.Empty, false, null, [], null, "onboarding");
                return true;
            case MarketChange.NodeStatus s:
                // Opened, it is free from now; closed or retired, its idle stretch is over, the market raising no event for that.
                return _nodes.TryGetValue(s.NodeId, out var moved) && Set(moved with
                {
                    Status = s.Status, HoldsKey = s.Holds ?? moved.HoldsKey,
                    FreeSince = s.Status == BoardNode.Open && moved.Status != BoardNode.Open ? now : moved.FreeSince,
                    IdleSince = s.Status is BoardNode.Closed or BoardNode.Retired ? null : moved.IdleSince
                });
            case MarketChange.NodeIdled i:
                // The market told a stretch: its people are owed one email of it (spec#333), asked until the accounts' component records
                // what came of it. Heard on the subscription only: a stretch an alignment shows was told before market-pm watched. The
                // same stretch heard again (an alignment folds what arrived since the confirmation twice) owes nothing new.
                if (!_nodes.TryGetValue(i.NodeId, out var idled)) return false;
                var owed = idled.Mail?.Since == i.Since || idled.MailDoneSince == i.Since ? idled.Mail : new IdleMail(i.Since, now + IdleMail.For);
                return Set(idled with { IdleSince = i.Since, Mail = owed });
            case MarketChange.NodeIdleEnded i:
                // An order placed on it: the stretch is over, and an email not recorded yet is owed to nobody.
                return _nodes.TryGetValue(i.NodeId, out var active) && Set(active with { IdleSince = null, Mail = null, MailDoneSince = active.Mail?.Since ?? active.MailDoneSince });
            case MarketChange.IdleMailSettled m:
                var settled = _nodes.Values.FirstOrDefault(n => n.Mail is { } mail && SameStretch(mail.Since, m.Since) && n.Name == m.Node && string.Equals(n.TenantId, m.TenantId, StringComparison.OrdinalIgnoreCase));
                return settled is not null && Set(settled with { Mail = null, MailDoneSince = settled.Mail!.Since });
            case MarketChange.OwnNodesOnly o:
                if (_ownNodesOnly == o.On) return false;
                _ownNodesOnly = o.On;
                return true;
            case MarketChange.IdleNotice i:
                if (_idleNoticeSeconds == i.Seconds) return false;
                _idleNoticeSeconds = i.Seconds;
                return true;
            case MarketChange.Deleted d:
                var gone = false;
                if (d.Order is { } order) { Gone(order, now); Freed(_orders.GetValueOrDefault(order)?.NodeId, now); gone |= _orders.Remove(order); gone |= _outputs.Remove(order); Gone(OutputKey(order), now); }
                if (d.NodeId is { } node) { Gone(node, now); gone |= _nodes.Remove(node); }
                return gone;
            default:
                return false;
        }
    }

    /// <summary>
    /// A node's readings: when it was last heard, its devices, the host memory its jobs share, its free disk and what it offers an
    /// order, so a node registered or restarted since the board was read is placed by its own readings. A node not supervised is no node of the market's.
    /// </summary>
    public bool Apply(ReadingSignal.Reading reading)
    {
        if (!_nodes.TryGetValue(reading.NodeId, out var node)) return false;
        if (node.HeardAt is { } heard && heard >= reading.ReceivedAt) return false;
        _nodes[reading.NodeId] = node with { HeardAt = reading.ReceivedAt, Devices = (JsonArray)reading.Devices.DeepClone(), HostMemoryBytes = reading.HostMemoryBytes, FreeDiskBytes = reading.FreeDiskBytes, ImageBoundBytes = reading.ImageBoundBytes, Draining = reading.Draining, Held = reading.Held, JobNetwork = reading.JobNetwork, JobPort = reading.JobPort, JobLand = reading.JobLand, ImageRoomBytes = reading.ImageRoomBytes, DownloadBytesPerSecond = reading.DownloadBytesPerSecond };
        return true;
    }

    /// <summary>
    /// The API took the email command of a node's idle stretch: it is asked again only after <see cref="IdleMail.Again"/>, and only while
    /// the accounts' component has recorded nothing of it. A later stretch, or one the node has left, is untouched.
    /// </summary>
    public bool IdleMailAsked(string tenantId, string node, DateTime since, DateTime now)
    {
        var asked = _nodes.Values.FirstOrDefault(n => n.TenantId == tenantId && n.Name == node && n.Mail?.Since == since);
        return asked is not null && Set(asked with { Mail = asked.Mail! with { NextAt = now + IdleMail.Again } });
    }

    /// <summary>A stretch is its node and when it began, to the second, as the accounts' component keys it.</summary>
    private static bool SameStretch(DateTime a, DateTime b) => a.Ticks / TimeSpan.TicksPerSecond == b.Ticks / TimeSpan.TicksPerSecond;

    /// <summary>The board to decide on: every live order, oldest first, and every node.</summary>
    public Board Snapshot(TelemetryPulse pulse) =>
        new(_orders.Values.OrderBy(o => o.QueuedAt).ThenBy(o => o.Order, StringComparer.Ordinal).ToList(), _nodes.Values.ToList(), pulse,
            _outputs.Values.OrderBy(o => o.EndedAt).ThenBy(o => o.Order, StringComparer.Ordinal).ToList(), _inputSeconds, _outputSeconds, _ownNodesOnly, _idleNoticeSeconds);

    private static string OutputKey(string order) => $"output|{order}";

    private void Gone(string id, DateTime now)
    {
        Forget(now);
        _gone[id] = now;
    }

    private void Forget(DateTime now)
    {
        foreach (var old in _gone.Where(g => now - g.Value > GoneFor).Select(g => g.Key).ToList()) _gone.Remove(old);
    }

    private bool Change(string order, Func<BoardOrder, BoardOrder> change)
    {
        if (!_orders.TryGetValue(order, out var o)) return false;
        var changed = change(o);
        if (changed == o) return false;
        _orders[order] = changed;
        return true;
    }

    /// <summary>An order left the node it was placed on: the node is free from then, or from what freed it later (it came up, it was opened).</summary>
    private void Freed(string? nodeId, DateTime at)
    {
        if (nodeId is null || !_nodes.TryGetValue(nodeId, out var node)) return;
        _nodes[nodeId] = node with { FreeSince = node.FreeSince >= at ? node.FreeSince : at, OrderLeftAt = node.OrderLeftAt >= at ? node.OrderLeftAt : at };
    }

    private bool Set(BoardNode node)
    {
        if (_nodes.TryGetValue(node.NodeId, out var was) && was == node) return false;
        _nodes[node.NodeId] = node;
        return true;
    }
}
