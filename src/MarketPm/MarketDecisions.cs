using System.Text.Json.Nodes;

namespace Windlet.ProcessManagers.MarketPm;

/// <summary>The bounds the market keeps.</summary>
public sealed record MarketRules(TimeSpan NodeSilence, TimeSpan StopGrace, TimeSpan QueueWait, TimeSpan PulseFresh);

/// <summary>One command of the market, sent through the platform API on the account's route; its id is what it is for.</summary>
public sealed record MarketCommand(string Schema, string Type, string TenantId, string Id, JsonObject Data, string Why)
{
    public string? Order => (Data["CorrelationId"] ?? Data["Order"])?.GetValue<string>();
}

/// <summary>A placement sent and not yet on the board: its device stays held and its order is not placed again.</summary>
public sealed record Placement(string Order, string NodeId, string Device, DateTime SentAt);

/// <summary>
/// What the market must be told, read off one board at one moment. Pure: the board, the clock, since when the telemetry has been
/// current and the placements in flight in, the commands out.
/// <list type="bullet">
/// <item>A node heard within the silence bound, holding a key and not up: up. A node up that holds no key (retired, or its key
/// revoked): lost at once, since nothing it sends is heard any more. A node up and unheard past the bound: lost, but only
/// once the readings have been trusted (the edge's pulse fresh, the readings queue live, the state aligned) for the whole bound,
/// so an outage of the edge or of the queue, or a start, never loses a node that was talking.</item>
/// <item>A placed order not started past the board's storage.input_seconds: failed, inputs-not-fetched. An output pending past storage.output_seconds: fail-job-output. A queued order is placed only where the node's free disk, less the disks it keeps, holds its disk.</item>
/// <item>A placed order whose node is not up (or lost now): failed, node-lost. A stop its node did not confirm within the grace:
/// ended. A job running past its DeadlineSeconds: asked to stop.</item>
/// <item>A queued order, oldest first: placed on the smallest free device that meets its floors (a bigger one only once every smaller one that fits is taken); an order by an offer or a filter only on a device whose name one of its accepted offers names, the cheapest such offer first and the smallest device within it, placed as that offer (spec#253); of a node that is up, holds a key,
/// is on the market (a node of the fleet once opened, a node registered on an account until closed) and whose jobs' shared host memory, less the floors of its live orders, its placements in flight and those decided before it
/// on this read, still holds the order's (a device is free when it is not busy, runs no live order and is held by no placement in
/// flight); with none, failed no-node-in-time once its wait (DeadlineSeconds, else the queue's) is over.</item>
/// <item>A node up, holding a key and on the market, with no order placed on it and no placement in flight to it or decided on this read, free for
/// the platform's market.idle_node_seconds or more (off at 0 or none) and not told idle yet: told idle, since when it was free (spec#333). A node
/// told idle with an order placed on it: told active. Each at most once a stretch: the first's id is the node and the since, the second's the
/// node and the idle stretch it ends, the market guards each on the node's stream, and once its event is folded (NodeIdledV1 sets the
/// stretch, NodeIdleEndedV1 clears it) nothing more is decided; until then a second send is the same command.</item>
/// </list>
/// </summary>
public static class MarketDecisions
{
    public const string IdleEmailSchema = "send-idle-node-email";
    public const string NodeLost = "node-lost";
    public const string NoNodeInTime = "no-node-in-time";
    public const string InputsNotFetched = "inputs-not-fetched";
    public const int DefaultInputSeconds = 3600;
    public const int DefaultOutputSeconds = 7200;
    public const string OutputNotUploadedReason = "its output was not uploaded within storage.output_seconds";

    public static IReadOnlyList<MarketCommand> Decide(Board board, DateTime now, DateTime? telemetryCurrentSince, IReadOnlyCollection<Placement> inFlight, MarketRules rules)
    {
        var commands = new List<MarketCommand>();
        var trusted = telemetryCurrentSince is { } since && now - since >= rules.NodeSilence;
        var lostNow = new HashSet<string>(StringComparer.Ordinal);

        foreach (var node in board.Nodes)
        {
            var heard = node.HeardAt is { } at && now - at <= rules.NodeSilence;
            if (!node.IsUp && node.HoldsKey && heard)
                commands.Add(NodeCommand("mark-node-up", "MarkNodeUp", node, $"from {node.State}", $"heard at {node.HeardAt:O}"));
            else if (node.IsUp && !node.HoldsKey)
            {
                lostNow.Add(node.NodeId);
                commands.Add(NodeCommand("mark-node-lost", "MarkNodeLost", node, "no key", "holds no key"));
            }
            else if (node.IsUp && !heard && trusted)
            {
                lostNow.Add(node.NodeId);
                commands.Add(NodeCommand("mark-node-lost", "MarkNodeLost", node, $"{node.HeardAt:O}", node.HeardAt is { } last ? $"silent since {last:O}" : "never heard"));
            }
        }

        var up = board.Nodes.Where(n => n.IsUp && !lostNow.Contains(n.NodeId)).ToDictionary(n => n.NodeId, StringComparer.Ordinal);
        var placingOn = inFlight.Select(p => p.NodeId).ToHashSet(StringComparer.Ordinal);
        var held = new HashSet<(string, string)>(board.Orders.Where(o => o.Placed && o.Device is not null).Select(o => (o.NodeId!, o.Device!)));
        held.UnionWith(inFlight.Select(p => (p.NodeId, p.Device)));
        var placing = inFlight.Select(p => p.Order).ToHashSet(StringComparer.Ordinal);
        var floors = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var o in board.Orders) floors.TryAdd(o.Order, o.HostMemoryBytes ?? 0);
        var holding = new Dictionary<string, long>(StringComparer.Ordinal);
        void Hold(string nodeId, long bytes) => holding[nodeId] = holding.GetValueOrDefault(nodeId) + bytes;
        foreach (var o in board.Orders.Where(o => o.Placed && o.NodeId is not null)) Hold(o.NodeId!, o.HostMemoryBytes ?? 0);
        var placed = board.Orders.Where(o => o.Placed).Select(o => o.Order).ToHashSet(StringComparer.Ordinal);
        foreach (var p in inFlight.Where(p => !placed.Contains(p.Order))) Hold(p.NodeId, floors.GetValueOrDefault(p.Order));
        var disks = new Dictionary<string, long>(StringComparer.Ordinal);
        void HoldDisk(string nodeId, long bytes) => disks[nodeId] = disks.GetValueOrDefault(nodeId) + bytes;
        foreach (var o in board.Orders.Where(o => o.Placed)) HoldDisk(o.NodeId!, o.DiskBytes ?? 0);
        foreach (var output in board.Outputs ?? []) if (output.NodeId is { } outputNode) HoldDisk(outputNode, output.DiskBytes ?? 0);
        var diskOf = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var o in board.Orders) diskOf.TryAdd(o.Order, o.DiskBytes ?? 0);
        foreach (var p in inFlight.Where(p => !placed.Contains(p.Order))) HoldDisk(p.NodeId, diskOf.GetValueOrDefault(p.Order));
        var running = board.Orders.Where(o => o.Placed).Select(o => o.NodeId!).ToHashSet(StringComparer.Ordinal);
        var inputWait = TimeSpan.FromSeconds(board.InputSeconds ?? DefaultInputSeconds);
        var outputWait = TimeSpan.FromSeconds(board.OutputSeconds ?? DefaultOutputSeconds);

        foreach (var order in board.Orders)
        {
            if (order.Placed)
            {
                if (!up.ContainsKey(order.NodeId!))
                    commands.Add(OrderCommand("fail-job", "FailJob", order, NodeLost, "its node is not up", ("Why", NodeLost), ("NodeId", order.NodeId!)));
                else if (order.StoppingSince is { } stopping)
                {
                    if (now - stopping > rules.StopGrace)
                        commands.Add(OrderCommand("end-unconfirmed-stop", "EndUnconfirmedStop", order, null, $"asked to stop at {stopping:O}"));
                }
                else if (order.StartedAt is { } started && order.DeadlineSeconds is { } deadline && now - started > TimeSpan.FromSeconds(deadline))
                    commands.Add(OrderCommand("stop-overdue-job", "StopOverdueJob", order, null, $"started at {started:O}, deadline {deadline}s"));
                else if (order.StartedAt is null && order.PlacedAt is { } placedAt && now - placedAt > inputWait)
                    commands.Add(OrderCommand("fail-job", "FailJob", order, InputsNotFetched, $"placed at {placedAt:O}, not started in {inputWait.TotalSeconds}s", ("Why", InputsNotFetched), ("NodeId", order.NodeId!)));
                continue;
            }
            if (placing.Contains(order.Order)) continue;

            if (FreeDevice(order, up.Values, held, holding, disks, running, board.OwnNodesOnly) is { } free)
            {
                held.Add((free.Node.NodeId, free.Device));
                placingOn.Add(free.Node.NodeId);
                Hold(free.Node.NodeId, order.HostMemoryBytes ?? 0);
                HoldDisk(free.Node.NodeId, order.DiskBytes ?? 0);
                (string, string)[] where = [("NodeId", free.Node.NodeId), ("Node", free.Node.Name), ("NodeTenantId", free.Node.TenantId), ("Device", free.Device)];
                commands.Add(OrderCommand("place-job", "PlaceJob", order, $"{free.Node.NodeId}|{free.Device}",
                    $"on {free.Node.Name} of {free.Node.TenantId}, {free.Device}{(free.Offer is { } sold ? $", as {sold}" : "")}",
                    free.Offer is { } offer ? [.. where, ("Offer", offer)] : where));
                continue;
            }
            var wait = order.DeadlineSeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : rules.QueueWait;
            if (now - order.WaitingSince >= wait)
                commands.Add(OrderCommand("fail-job", "FailJob", order, NoNodeInTime, $"queued at {order.WaitingSince:O}, no node in {wait.TotalSeconds}s", ("Why", NoNodeInTime)));
        }
        foreach (var output in board.Outputs ?? [])
            if (now - output.EndedAt > outputWait)
                commands.Add(new("fail-job-output", "FailJobOutput", output.TenantId, DeterministicId.V5($"market-pm|fail-job-output|{output.Order}|"),
                    new JsonObject { ["Order"] = output.Order, ["TenantId"] = output.TenantId, ["Reason"] = OutputNotUploadedReason },
                    $"ended at {output.EndedAt:O}, not stored in {outputWait.TotalSeconds}s"));

        // Idle nodes (spec#333), after the placements, so a node given an order on this very read is not told idle. A node not up has no
        // stretch to tell or end: the market ends it itself when the node is lost, closed or retired.
        foreach (var node in up.Values)
        {
            var busy = running.Contains(node.NodeId);
            if (node.IdleSince is { } idleSince)
            {
                // An order on it now, or one that came and went between two reads: market-pm saw it leave the node later than the stretch says.
                // Never read off free-since, which a start or a gap in the subscription moves with no order at all.
                var ranSince = node.OrderLeftAt is { } left && left - idleSince > SameMoment;
                if (busy || ranSince)
                    commands.Add(NodeCommand("mark-node-active", "MarkNodeActive", node, Iso(idleSince), $"{(busy ? "an order is placed on it" : $"an order ran on it until {Iso(node.OrderLeftAt!.Value)}")}, idle since {Iso(idleSince)}"));
            }
            else if (board.TellsIdle && node.HoldsKey && node.OnMarket && !busy && !placingOn.Contains(node.NodeId)
                     && node.FreeSince is { } freeSince && now - freeSince >= TimeSpan.FromSeconds(board.IdleNoticeSeconds!.Value))
                commands.Add(NodeCommand("mark-node-idle", "MarkNodeIdle", node, Iso(freeSince), $"nothing placed on it since {Iso(freeSince)}, {board.IdleNoticeSeconds}s or more", ("Since", Iso(freeSince))));
        }

        // The email of an idle stretch the market told (spec#333): asked of the accounts' component on the node's account's route until it
        // records what came of it, whatever became of the node since, since the machine sat idle and its people are owed the word. Its id
        // is the node and the stretch, and the component emails nobody twice for one.
        foreach (var node in board.Nodes.Where(n => n.Mail is { } mail && mail.Due(now)))
            commands.Add(NodeCommand(IdleEmailSchema, "SendIdleNodeEmail", node, Iso(node.Mail!.Since), $"told idle since {Iso(node.Mail.Since)}", ("Since", Iso(node.Mail.Since))));
        return commands;
    }

    /// <summary>The read model keeps a moment to the millisecond: two within a second are the same one.</summary>
    private static readonly TimeSpan SameMoment = TimeSpan.FromSeconds(1);

    /// <summary>A moment as a command carries it and as an id is made from it: ISO 8601, UTC, as every time here is.</summary>
    private static string Iso(DateTime at) => DateTime.SpecifyKind(at, DateTimeKind.Utc).ToString("O", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// The smallest free device that meets the order's floors, by its memory, on any node that can take it: a small order takes a
    /// MIG instance before a whole card, a larger one the closest card that holds it, and an order spills onto a bigger device only
    /// once every smaller one that fits is taken. Devices of the same memory are taken in the board's order. A node draining to upgrade
    /// itself takes none of it, nor does one the edge holds for its build's contract (spec#134), nor one under the order's node floors, its image room and its link (spec#287). An order by an offer or a filter takes only a device whose reported name one of its accepted offers names: the
    /// cheapest such offer wins, then the smallest device within it, and a device no accepted offer names takes none of it (spec#253).
    /// While the platform's market.own_nodes_only holds, only a node of the order's own account takes it (spec#290, the private fleet), and so
    /// for an order taken by its account's own card (spec#291) whatever the setting.
    /// </summary>
    private static (BoardNode Node, string Device, string? Offer)? FreeDevice(BoardOrder order, IEnumerable<BoardNode> up, HashSet<(string, string)> held, IReadOnlyDictionary<string, long> holding,
        IReadOnlyDictionary<string, long> disks, IReadOnlySet<string> running, bool ownNodesOnly)
    {
        (BoardNode Node, string Device, string? Offer)? best = null;
        var bestPrice = decimal.MaxValue;
        var bestMemory = long.MaxValue;
        foreach (var node in up.Where(n => n.HoldsKey && n.OnMarket && (!(ownNodesOnly || order.ByOwnCard) || string.Equals(n.TenantId, order.TenantId, StringComparison.Ordinal)) && !n.Draining && !n.Held && !order.Tried(n.NodeId) && Fit.GivesNetwork(n, order.Network) && Fit.GivesPort(n, order.Port) && Fit.GivesLand(n, order.Land) && Fit.HoldsImage(n, order.ImageBytes) && Fit.GivesHostMemory(n, order.HostMemoryBytes, holding.GetValueOrDefault(n.NodeId)) && Fit.HasDisk(n, order.DiskBytes, disks.GetValueOrDefault(n.NodeId))
            && Fit.HasImageRoom(n, order.ImageRoomFloorBytes, running.Contains(n.NodeId)) && Fit.HasLink(n, order.DownloadFloorBytesPerSecond)))
            foreach (var device in node.Devices.OfType<JsonObject>())
            {
                if (Fit.Id(device) is not { } id || Fit.IsBusy(device) || held.Contains((node.NodeId, id))) continue;
                if (!Fit.Meets(device, order.MemoryBytes, order.ComputeApi, order.ComputeVersion)) continue;
                var sold = order.Accepted is { } accepted ? accepted.Where(a => a.Names(Fit.Name(device))).OrderBy(a => a.PricePerSecond).FirstOrDefault() : null;
                if (order.Accepted is not null && sold is null) continue;
                var price = sold?.PricePerSecond ?? 0m;
                var memory = Fit.TotalMemory(device);
                if (price > bestPrice || (price == bestPrice && memory >= bestMemory)) continue;
                best = (node, id, sold?.Offer);
                bestPrice = price;
                bestMemory = memory;
            }
        return best;
    }

    /// <summary>A node's command: its id is the node and what it was decided on (the state it leaves, the silence since its last reading, the idle stretch it starts or ends).</summary>
    private static MarketCommand NodeCommand(string schema, string type, BoardNode node, string what, string why, params (string Name, string Value)[] fields)
    {
        var data = new JsonObject { ["TenantId"] = node.TenantId, ["Node"] = node.Name };
        foreach (var (name, value) in fields) data[name] = value;
        return new(schema, type, node.TenantId, DeterministicId.V5($"market-pm|{schema}|{node.NodeId}|{what}"), data, why);
    }

    /// <summary>An order's command: its id is the order and what it decides, so a second read never makes a second one.</summary>
    private static MarketCommand OrderCommand(string schema, string type, BoardOrder order, string? what, string why, params (string Name, string Value)[] fields)
    {
        var data = new JsonObject { ["CorrelationId"] = order.Order, ["TenantId"] = order.TenantId };
        foreach (var (name, value) in fields) data[name] = value;
        // An attempt's command is its own: the same decision on the order's next attempt is not held back as already sent.
        var key = order.Attempt > 1 ? $"{what}|attempt {order.Attempt}" : what;
        return new(schema, type, order.TenantId, DeterministicId.V5($"market-pm|{schema}|{order.Order}|{key}"), data, why);
    }
}
