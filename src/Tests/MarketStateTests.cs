using System.Text.Json.Nodes;
using Windlet.ProcessManagers.MarketPm;
using static Tests.Boards;

namespace Tests;

/// <summary>
/// market-pm's process state: the board loaded at an alignment, every event and reading folded in since, each fold a set so a
/// second delivery changes nothing; what ended stays gone though a late board still shows it; a node keeps its latest readings.
/// </summary>
public class MarketStateTests
{
    private static readonly TelemetryPulse Pulse = new(Now, true);

    [Test]
    public void An_order_queued_placed_started_and_asked_to_stop_is_folded_and_a_second_delivery_changes_nothing()
    {
        var state = new MarketState();
        state.Load(Of([], [Node()]), Now);
        var queued = new MarketChange.OrderQueued(Queued());
        Assert.That(state.Apply(queued, Now), Is.True);
        Assert.That(state.Apply(new MarketChange.OrderPlaced("o-1", "n-1", "gpu-0"), Now), Is.True);
        Assert.That(state.Apply(queued, Now), Is.False, "a queuing delivered again never undoes the placement");
        Assert.That(state.Apply(new MarketChange.OrderStarted("o-1", Now), Now), Is.True);
        Assert.That(state.Apply(new MarketChange.OrderStarted("o-1", Now.AddSeconds(9)), Now), Is.False, "started once, when it first started");
        Assert.That(state.Apply(new MarketChange.OrderStopping("o-1", Now), Now), Is.True);
        Assert.That(state.Apply(new MarketChange.OrderStopping("o-1", Now), Now), Is.False);

        var order = state.Snapshot(Pulse).Orders.Single();
        Assert.That((order.NodeId, order.Device, order.StartedAt, order.StoppingSince), Is.EqualTo(("n-1", "gpu-0", (DateTime?)Now, (DateTime?)Now)));
    }

    [Test]
    public void An_order_its_node_failed_is_off_that_node_for_good_and_a_second_delivery_changes_nothing()
    {
        var state = new MarketState();
        state.Load(Of([], [Node()]), Now);
        state.Apply(new MarketChange.OrderQueued(Queued()), Now);
        state.Apply(new MarketChange.OrderPlaced("o-1", "n-1", "gpu-0"), Now);
        Assert.That(state.Apply(new MarketChange.OrderRequeued("o-1", "n-1", 2, Now.AddSeconds(5)), Now), Is.True);
        var requeued = state.Snapshot(new TelemetryPulse(Now, true)).Orders.Single();
        Assert.That((requeued.Placed, requeued.StoppingSince, requeued.Attempt, requeued.RequeuedAt, requeued.Tried("n-1")), Is.EqualTo((false, (DateTime?)null, 2, (DateTime?)Now.AddSeconds(5), true)), "off its node, never on it again");
        Assert.That(state.Apply(new MarketChange.OrderRequeued("o-1", "n-1", 2, Now.AddSeconds(5)), Now), Is.False, "folded twice: as once");
        state.Apply(new MarketChange.OrderPlaced("o-1", "n-2", "gpu-0"), Now);
        Assert.That(state.Apply(new MarketChange.OrderRequeued("o-1", "n-1", 2, Now.AddSeconds(5)), Now), Is.False, "an earlier attempt's requeue never undoes the next placement");
        Assert.That(state.Snapshot(Pulse).Orders.Single().NodeId, Is.EqualTo("n-2"));
    }

    [Test]
    public void A_board_read_after_the_requeue_stays_queued_when_the_earlier_attempts_placement_and_requeue_are_replayed_onto_it()
    {
        var state = new MarketState();
        var requeued = Queued() with { Attempt = 2, RequeuedAt = Now, TriedNodes = new HashSet<string> { "n-1" } };
        state.Load(Of([requeued], [Node()]), Now);
        state.Apply(new MarketChange.OrderPlaced("o-1", "n-1", "gpu-0", Now.AddSeconds(-30)), Now);
        state.Apply(new MarketChange.OrderRequeued("o-1", "n-1", 2, Now), Now);
        Assert.That(state.Snapshot(Pulse).Orders.Single().Placed, Is.False, "queued, to be placed on another node");

        state.Load(Of([requeued with { NodeId = "n-1", Device = "gpu-0", Attempt = 2 }], [Node()]), Now);
        Assert.That(state.Apply(new MarketChange.OrderRequeued("o-1", "n-1", 2, Now), Now), Is.True, "a stale placement on the node that failed it is undone by its requeue");
        Assert.That(state.Snapshot(Pulse).Orders.Single().Placed, Is.False);
    }

    [Test]
    public void What_ended_stays_gone_though_a_late_board_still_shows_it_and_a_later_board_replaces_the_rest()
    {
        var state = new MarketState();
        state.Load(Of([Queued("o-1"), Queued("o-2", queued: Now.AddSeconds(-20))], [Node()]), Now);
        Assert.That(state.Apply(new MarketChange.OrderEnded("o-1"), Now), Is.True);
        Assert.That(state.Apply(new MarketChange.Deleted("o-2", null), Now), Is.True);

        state.Load(Of([Queued("o-1"), Queued("o-2")], [Node()]), Now.AddSeconds(5));
        Assert.That(state.Snapshot(Pulse).Orders, Is.Empty, "the read model had not caught up");
        state.Apply(new MarketChange.OrderQueued(Queued("o-1")), Now.AddSeconds(5));
        Assert.That(state.Snapshot(Pulse).Orders, Is.Empty, "its queuing delivered again does not bring it back");

        state.Apply(new MarketChange.OrderQueued(Queued("o-4", queued: Now.AddSeconds(-30))), Now);
        state.Load(Of([Queued("o-3"), Placed("o-5"), Queued("o-1")], [Node(), Node("n-2")]), Now.AddSeconds(15));
        Assert.That(state.Snapshot(Pulse).Orders.Select(o => (o.Order, o.Placed)), Is.EqualTo(new[] { ("o-5", true), ("o-3", false) }),
            "oldest first; o-4, not on the board, is not supervised: the board is read in place of what was");
        Assert.That(state.Nodes, Is.EqualTo(2));

        state.Load(Of([Queued("o-1")]), Now + MarketState.GoneFor + TimeSpan.FromSeconds(1));
        Assert.That(state.Snapshot(Pulse).Orders.Single().Order, Is.EqualTo("o-1"), "forgotten once long gone: the board is the truth again");
    }

    [Test]
    public void A_node_is_registered_changed_and_deleted_by_its_events()
    {
        var state = new MarketState();
        state.Load(Of(), Now);
        Assert.That(state.Apply(new MarketChange.NodeState("n-1", "up"), Now), Is.False, "no node of the market's yet");
        Assert.That(state.Apply(new MarketChange.NodeRegistered("n-1", "op", "lab-a"), Now), Is.True);
        Assert.That(state.Apply(new MarketChange.NodeState("n-1", "up"), Now), Is.True);
        Assert.That(state.Apply(new MarketChange.NodeState("n-1", "up"), Now), Is.False);
        Assert.That(state.Apply(new MarketChange.NodeKey("n-1", false), Now), Is.True);
        var node = state.Snapshot(Pulse).Nodes.Single();
        Assert.That((node.TenantId, node.Name, node.State, node.HoldsKey, node.HeardAt), Is.EqualTo(("op", "lab-a", "up", false, (DateTime?)null)));

        Assert.That(state.Apply(new MarketChange.Deleted(null, "n-1"), Now), Is.True);
        state.Load(Of([], [Node()]), Now);
        Assert.That(state.Snapshot(Pulse).Nodes, Is.Empty);
    }

    [Test]
    public void A_node_of_the_fleet_is_onboarded_keyed_opened_closed_and_retired_by_its_events()
    {
        var state = new MarketState();
        state.Load(Of(), Now);
        Assert.That(state.Apply(new MarketChange.NodeStatus("n-1", "open", null), Now), Is.False, "no node of the market's yet");
        Assert.That(state.Apply(new MarketChange.NodeOnboarding("n-1", "fleet-001", "verda-a100-1"), Now), Is.True);
        Assert.That(state.Apply(new MarketChange.NodeOnboarding("n-1", "fleet-001", "verda-a100-1"), Now), Is.False, "a new token changes nothing supervised");
        Assert.That((state.Snapshot(Pulse).Nodes.Single().Status, state.Snapshot(Pulse).Nodes.Single().HoldsKey), Is.EqualTo(("onboarding", false)));

        Assert.That(state.Apply(new MarketChange.NodeStatus("n-1", "onboarded", true), Now), Is.True);
        Assert.That(state.Apply(new MarketChange.NodeStatus("n-1", "onboarded", true), Now), Is.False);
        Assert.That(state.Apply(new MarketChange.NodeStatus("n-1", "open", null), Now), Is.True);
        var open = state.Snapshot(Pulse).Nodes.Single();
        Assert.That((open.TenantId, open.Name, open.Status, open.HoldsKey, open.OnMarket), Is.EqualTo(("fleet-001", "verda-a100-1", "open", true, true)));

        Assert.That(state.Apply(new MarketChange.NodeStatus("n-1", "closed", null), Now), Is.True);
        Assert.That(state.Snapshot(Pulse).Nodes.Single().OnMarket, Is.False);
        Assert.That(state.Apply(new MarketChange.NodeStatus("n-1", "retired", false), Now), Is.True);
        Assert.That((state.Snapshot(Pulse).Nodes.Single().Status, state.Snapshot(Pulse).Nodes.Single().HoldsKey), Is.EqualTo(("retired", false)));
    }

    [Test]
    public void A_reading_is_when_a_known_node_was_last_heard_and_its_devices_and_an_older_one_changes_nothing()
    {
        var state = new MarketState();
        state.Load(Of([], [Node(heard: Now.AddSeconds(-5))]), Now);
        var devices = new JsonArray(Device("gpu-1"));
        Assert.That(state.Apply(new ReadingSignal.Reading("n-1", devices, Now, 32 * Gb, Draining: true)), Is.True);
        Assert.That(state.Apply(new ReadingSignal.Reading("n-1", new JsonArray(), Now.AddSeconds(-1))), Is.False, "older");
        Assert.That(state.Snapshot(Pulse).Nodes.Single().Draining, Is.True, "the reading's draining");
        Assert.That(state.Apply(new ReadingSignal.Reading("n-9", new JsonArray(), Now)), Is.False, "no node of the market's");
        var node = state.Snapshot(Pulse).Nodes.Single();
        Assert.That((node.HeardAt, node.Devices.ToJsonString(), node.HostMemoryBytes), Is.EqualTo(((DateTime?)Now, devices.ToJsonString(), (long?)(32 * Gb))));
        Assert.That(state.Snapshot(Pulse).Telemetry, Is.EqualTo(Pulse));
        Assert.That(state.Apply(new ReadingSignal.Reading("n-1", devices, Now.AddSeconds(1), 32 * Gb, Held: true)), Is.True);
        Assert.That((state.Snapshot(Pulse).Nodes.Single().Held, state.Snapshot(Pulse).Nodes.Single().Draining), Is.EqualTo((true, false)), "the latest reading's hold");
    }

    [Test]
    public void A_node_registered_after_the_board_was_read_is_placed_by_its_own_readings()
    {
        var state = new MarketState();
        state.Load(Of([], []), Now);
        state.Apply(new MarketChange.NodeRegistered("n-1", "op", "lab-a"), Now);
        Assert.That(state.Apply(new ReadingSignal.Reading("n-1", new JsonArray(Device("gpu-0")), Now, 32 * Gb, FreeDiskBytes: 100 * Gb, ImageBoundBytes: 25 * Gb, ImageRoomBytes: 60 * Gb, DownloadBytesPerSecond: 20_000_000)), Is.True);
        var node = state.Snapshot(Pulse).Nodes.Single();
        Assert.That((node.FreeDiskBytes, node.ImageBoundBytes), Is.EqualTo(((long?)(100 * Gb), (long?)(25 * Gb))), "its free disk and image bound");
        Assert.That((node.ImageRoomBytes, node.DownloadBytesPerSecond), Is.EqualTo(((long?)(60 * Gb), (long?)20_000_000)), "its image room and link");

        state.Load(Of([], [Node(heard: Now.AddMinutes(-10))]), Now.AddSeconds(5));
        node = state.Snapshot(Pulse).Nodes.Single();
        Assert.That((node.FreeDiskBytes, node.ImageBoundBytes), Is.EqualTo(((long?)(100 * Gb), (long?)(25 * Gb))), "a board behind the readings does not take them back");
        Assert.That(node.ImageRoomBytes, Is.EqualTo((long?)(60 * Gb)), "nor its image room");

        state.Apply(new ReadingSignal.Reading("n-1", new JsonArray(Device("gpu-0")), Now.AddSeconds(10), 32 * Gb));
        node = state.Snapshot(Pulse).Nodes.Single();
        Assert.That((node.FreeDiskBytes, node.ImageBoundBytes), Is.EqualTo(((long?)null, (long?)null)), "restarted naming none: none again");
    }

    [Test]
    public void A_board_behind_the_readings_queue_does_not_take_a_nodes_latest_readings_back()
    {
        var state = new MarketState();
        state.Load(Of([], [Node(heard: Now.AddMinutes(-10))]), Now);
        var devices = new JsonArray(Device("gpu-1"));
        state.Apply(new ReadingSignal.Reading("n-1", devices, Now, 32 * Gb));
        state.Load(Of([], [Node(state: "lost", heard: Now.AddMinutes(-10), hostMemory: 16 * Gb)]), Now.AddSeconds(5));
        var node = state.Snapshot(Pulse).Nodes.Single();
        Assert.That((node.State, node.HeardAt, node.Devices.ToJsonString(), node.HostMemoryBytes), Is.EqualTo(("lost", (DateTime?)Now, devices.ToJsonString(), (long?)(32 * Gb))),
            "its state the board's, its readings the latest");

        state.Load(Of([], [Node(heard: Now.AddSeconds(3))]), Now.AddSeconds(5));
        Assert.That(state.Snapshot(Pulse).Nodes.Single().HeardAt, Is.EqualTo(Now.AddSeconds(3)), "a board ahead is the board's");
    }

    [Test]
    public void An_order_that_started_and_ended_waits_for_its_output_until_it_is_stored_or_failed()
    {
        var state = new MarketState();
        state.Load(Of([], [Node()]), Now);
        state.Apply(new MarketChange.OrderQueued(Queued() with { DiskBytes = 100 * Gb }), Now);
        state.Apply(new MarketChange.OrderPlaced("o-1", "n-1", "gpu-0", Now), Now);
        state.Apply(new MarketChange.OrderStarted("o-1", Now), Now);
        Assert.That(state.Apply(new MarketChange.OrderEnded("o-1", true), Now.AddMinutes(1)), Is.True);

        var pending = state.Snapshot(Pulse).Outputs!.Single();
        Assert.That((pending.Order, pending.TenantId, pending.EndedAt, pending.NodeId, pending.DiskBytes), Is.EqualTo(("o-1", "buyer", Now.AddMinutes(1), (string?)"n-1", (long?)100 * Gb)));

        Assert.That(state.Apply(new MarketChange.OutputSettled("o-1"), Now.AddMinutes(2)), Is.True);
        Assert.That(state.Apply(new MarketChange.OutputSettled("o-1"), Now.AddMinutes(2)), Is.False);
        Assert.That(state.Snapshot(Pulse).Outputs, Is.Empty);
    }

    [Test]
    public void An_order_that_never_started_or_failed_has_no_output_and_a_late_board_does_not_bring_a_settled_one_back()
    {
        var state = new MarketState();
        state.Load(Of([], [Node()]), Now);
        state.Apply(new MarketChange.OrderQueued(Queued()), Now);
        state.Apply(new MarketChange.OrderPlaced("o-1", "n-1", "gpu-0", Now), Now);
        state.Apply(new MarketChange.OrderEnded("o-1", true), Now);
        Assert.That(state.Snapshot(Pulse).Outputs, Is.Empty, "it never started");

        state.Apply(new MarketChange.OrderQueued(Queued("o-2")), Now);
        state.Apply(new MarketChange.OrderStarted("o-2", Now), Now);
        state.Apply(new MarketChange.OrderEnded("o-2", true), Now);
        state.Apply(new MarketChange.OutputSettled("o-2"), Now);
        state.Load(Of([], [Node()]) with { Outputs = [new BoardOutput("o-2", "buyer", Now, "n-1", null)] }, Now.AddSeconds(5));
        Assert.That(state.Snapshot(Pulse).Outputs, Is.Empty);
    }

    [Test]
    public void The_board_carries_the_outputs_pending_the_storage_waits_and_each_nodes_free_disk()
    {
        var json = System.Text.Json.Nodes.JsonNode.Parse(BoardJson())!.AsObject();
        json["outputs"] = new JsonArray(new JsonObject { ["order"] = "o-9", ["tenant_id"] = "buyer", ["ended_at"] = "2026-10-24T07:00:00Z", ["node_id"] = "n-1", ["disk_bytes"] = 100 * Gb });
        json["settings"] = new JsonObject { ["storage_input_seconds"] = 1800, ["storage_output_seconds"] = 3600 };
        json["orders"]![0]!["disk_bytes"] = 50 * Gb;
        json["orders"]![0]!["placed_at"] = "2026-10-24T07:59:55Z";
        json["nodes"]![0]!["free_disk_bytes"] = 400 * Gb;
        json["nodes"]![0]!["image_bound_bytes"] = 25 * Gb;
        json["nodes"]![0]!["draining"] = true;
        json["nodes"]![0]!["image_room_bytes"] = 5 * Gb;
        json["nodes"]![0]!["download_bytes_per_second"] = 2_400_000;
        json["orders"]![0]!["image_room_floor_bytes"] = 50 * Gb;
        json["orders"]![0]!["download_floor_bytes_per_second"] = 15_000_000;
        json["nodes"]![0]!["held"] = true;
        json["orders"]![0]!["image_bytes"] = 9 * Gb;
        json["nodes"]![0]!["job_network"] = true;
        json["orders"]![0]!["network"] = "sites";
        json["nodes"]![0]!["job_port"] = true;
        json["orders"]![0]!["port"] = 8080;
        json["nodes"]![0]!["job_land"] = true;
        json["orders"]![0]!["land"] = true;
        var board = Board.Parse(json.ToJsonString(), out _)!;
        Assert.That((board.Orders[0].ImageBytes, board.Nodes[0].ImageBoundBytes, board.Nodes[0].Draining), Is.EqualTo(((long?)9 * Gb, (long?)25 * Gb, true)));
        Assert.That((board.Orders[0].Network, board.Nodes[0].JobNetwork), Is.EqualTo(("sites", true)));
        Assert.That((board.Orders[0].Port, board.Nodes[0].JobPort), Is.EqualTo(((int?)8080, true)));
        Assert.That((board.Orders[0].Land, board.Nodes[0].JobLand), Is.EqualTo((true, true)));
        Assert.That(board.Nodes[0].Held, Is.True, "the board's hold, as the edge reads it");
        Assert.That((board.Orders[0].ImageRoomFloorBytes, board.Orders[0].DownloadFloorBytesPerSecond, board.Nodes[0].ImageRoomBytes, board.Nodes[0].DownloadBytesPerSecond),
            Is.EqualTo(((long?)50 * Gb, (long?)15_000_000, (long?)5 * Gb, (long?)2_400_000)), "the node floors, an order's and a node's own");
        Assert.That((board.Orders[0].DiskBytes, board.Orders[0].PlacedAt, board.Nodes[0].FreeDiskBytes), Is.EqualTo(((long?)50 * Gb, (DateTime?)Now.AddSeconds(-5), (long?)400 * Gb)));
        Assert.That(board.Outputs!.Single(), Is.EqualTo(new BoardOutput("o-9", "buyer", Now.AddHours(-1), "n-1", 100 * Gb)));
        Assert.That((board.InputSeconds, board.OutputSeconds), Is.EqualTo(((int?)1800, (int?)3600)));
        Assert.That(board.OwnNodesOnly, Is.False, "a board that does not say places as the marketplace does");
        json["settings"]!["market_own_nodes_only"] = true;
        Assert.That(Board.Parse(json.ToJsonString(), out _)!.OwnNodesOnly, Is.True, "the platform's market.own_nodes_only (spec#290)");
    }

    [Test]
    public void Own_nodes_only_set_is_folded_as_a_set_and_a_board_read_before_it_was_projected_is_overruled_by_the_fold_replayed_after()
    {
        var state = new MarketState();
        Assert.That(state.Apply(new MarketChange.OwnNodesOnly(true), Now), Is.True);
        Assert.That(state.Snapshot(new TelemetryPulse(Now, true)).OwnNodesOnly, Is.True, "placement follows the event at once, with no read");
        Assert.That(state.Apply(new MarketChange.OwnNodesOnly(true), Now), Is.False, "the same value again changes nothing");
        state.Load(Of(), Now);
        Assert.That(state.Snapshot(new TelemetryPulse(Now, true)).OwnNodesOnly, Is.False, "a board read before the index had it says off");
        state.Apply(new MarketChange.OwnNodesOnly(true), Now);
        Assert.That(state.Snapshot(new TelemetryPulse(Now, true)).OwnNodesOnly, Is.True, "folded again after the read, as every event since live is");
    }

    [Test]
    public void A_deleted_order_takes_its_pending_output_with_it_and_an_order_without_a_disk_expects_none()
    {
        var state = new MarketState();
        state.Load(Of([], [Node()]), Now);
        state.Apply(new MarketChange.OrderQueued(Queued() with { DiskBytes = 1 }), Now);
        state.Apply(new MarketChange.OrderPlaced("o-1", "n-1", "gpu-0", Now), Now);
        state.Apply(new MarketChange.OrderStarted("o-1", Now), Now);
        state.Apply(new MarketChange.OrderEnded("o-1", true), Now);
        Assert.That(state.Apply(new MarketChange.Deleted("o-1", null), Now), Is.True);
        Assert.That(state.Snapshot(Pulse).Outputs, Is.Empty);

        state.Apply(new MarketChange.OrderQueued(Queued("o-2")), Now);
        state.Apply(new MarketChange.OrderStarted("o-2", Now), Now);
        state.Apply(new MarketChange.OrderEnded("o-2", true), Now);
        Assert.That(state.Snapshot(Pulse).Outputs, Is.Empty, "taken before disks: no output");
    }

    [Test]
    public void A_stale_board_does_not_bring_back_the_output_of_a_deleted_order()
    {
        var state = new MarketState();
        state.Load(Of([], [Node()]) with { Outputs = [new BoardOutput("o-1", "buyer", Now, "n-1", 1)] }, Now);
        state.Apply(new MarketChange.Deleted("o-1", null), Now);
        state.Load(Of([], [Node()]) with { Outputs = [new BoardOutput("o-1", "buyer", Now, "n-1", 1)] }, Now.AddSeconds(5));
        Assert.That(state.Snapshot(Pulse).Outputs, Is.Empty);
    }
}
