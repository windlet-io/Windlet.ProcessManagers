using System.Text.Json.Nodes;
using Windlet.ProcessManagers.MarketPm;
using static Tests.Boards;

namespace Tests;

/// <summary>
/// market-pm's process state: the board loaded at the alignment, every event and reading folded in since, each fold a set so a
/// second delivery changes nothing; what ended stays gone though a late board still shows it; the second read only adds.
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
    public void What_ended_stays_gone_though_a_late_board_still_shows_it_and_the_second_read_only_adds()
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
        state.Apply(new MarketChange.OrderPlaced("o-4", "n-1", "gpu-0"), Now);
        Assert.That(state.Merge(Of([Queued("o-3"), Queued("o-4"), Queued("o-1")], [Node(), Node("n-2")]), Now.AddSeconds(15)), Is.EqualTo(2), "o-3 and n-2");
        Assert.That(state.Snapshot(Pulse).Orders.Select(o => (o.Order, o.Placed)), Is.EqualTo(new[] { ("o-4", true), ("o-3", false) }), "oldest first; o-4 kept as folded");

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
        state.Merge(Of([], [Node()]), Now);
        Assert.That(state.Snapshot(Pulse).Nodes, Is.Empty);
    }

    [Test]
    public void A_reading_is_when_a_known_node_was_last_heard_and_its_devices_and_an_older_one_changes_nothing()
    {
        var state = new MarketState();
        state.Load(Of([], [Node(heard: Now.AddSeconds(-5))]), Now);
        var devices = new JsonArray(Device("gpu-1"));
        Assert.That(state.Apply(new ReadingSignal.Reading("n-1", devices, Now)), Is.True);
        Assert.That(state.Apply(new ReadingSignal.Reading("n-1", new JsonArray(), Now.AddSeconds(-1))), Is.False, "older");
        Assert.That(state.Apply(new ReadingSignal.Reading("n-9", new JsonArray(), Now)), Is.False, "no node of the market's");
        var node = state.Snapshot(Pulse).Nodes.Single();
        Assert.That((node.HeardAt, node.Devices.ToJsonString()), Is.EqualTo(((DateTime?)Now, devices.ToJsonString())));
        Assert.That(state.Snapshot(Pulse).Telemetry, Is.EqualTo(Pulse));
    }
}
