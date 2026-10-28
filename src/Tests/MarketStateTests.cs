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
        Assert.That(state.Apply(new ReadingSignal.Reading("n-1", devices, Now, 32 * Gb)), Is.True);
        Assert.That(state.Apply(new ReadingSignal.Reading("n-1", new JsonArray(), Now.AddSeconds(-1))), Is.False, "older");
        Assert.That(state.Apply(new ReadingSignal.Reading("n-9", new JsonArray(), Now)), Is.False, "no node of the market's");
        var node = state.Snapshot(Pulse).Nodes.Single();
        Assert.That((node.HeardAt, node.Devices.ToJsonString(), node.HostMemoryBytes), Is.EqualTo(((DateTime?)Now, devices.ToJsonString(), (long?)(32 * Gb))));
        Assert.That(state.Snapshot(Pulse).Telemetry, Is.EqualTo(Pulse));
    }

    [Test]
    public void A_node_registered_after_the_board_was_read_sells_no_size_below_the_smallest_its_readings_name()
    {
        var state = new MarketState();
        state.Load(Of([], []), Now);
        state.Apply(new MarketChange.NodeRegistered("n-1", "op", "lab-a"), Now);
        Assert.That(state.Apply(new ReadingSignal.Reading("n-1", new JsonArray(Device("gpu-0")), Now, 32 * Gb, 32 * Gb)), Is.True);
        var node = state.Snapshot(Pulse).Nodes.Single();
        Assert.That((Fit.Sells(node, 8 * Gb), Fit.Sells(node, 32 * Gb)), Is.EqualTo((false, true)), "a small order never lands on the card its owner keeps for large");

        state.Load(Of([], [Node(heard: Now.AddMinutes(-10))]), Now.AddSeconds(5));
        Assert.That(state.Snapshot(Pulse).Nodes.Single().SmallestMemoryBytes, Is.EqualTo(32 * Gb), "a board behind the readings does not take it back");

        state.Apply(new ReadingSignal.Reading("n-1", new JsonArray(Device("gpu-0")), Now.AddSeconds(10), 32 * Gb));
        Assert.That(state.Snapshot(Pulse).Nodes.Single().SmallestMemoryBytes, Is.Null, "restarted naming none: every size again");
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
}
