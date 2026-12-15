using System.Text;
using System.Text.Json.Nodes;
using Windlet.ProcessManagers.MarketPm;
using static Tests.Boards;

namespace Tests;

/// <summary>
/// Idle nodes (Windlet.Ui#204): a node up, holding a key, on the market, with nothing placed on it nor being placed, free for the
/// platform's market.idle_node_seconds, is told idle once a stretch, and told active when an order is then placed on it. The decision, the
/// moment the clock names for it, the folds that keep each node's free-since and idle-since, and what is read off the events and the board.
/// </summary>
public class IdleNodesTests
{
    private const int Notice = 600;
    private static readonly TelemetryPulse Pulse = new(Now, true);
    private static readonly DateTime Free = Now.AddSeconds(-Notice);

    private static BoardNode FreeNode(string id = "n-1", DateTime? since = null) => Node(id) with { FreeSince = since ?? Free };

    private static Board Noticing(IEnumerable<BoardOrder>? orders = null, IEnumerable<BoardNode>? nodes = null, int? seconds = Notice) =>
        Of(orders, nodes) with { IdleNoticeSeconds = seconds };

    private static IReadOnlyList<string> Schemas(IEnumerable<MarketCommand> commands) => commands.Select(c => c.Schema).ToList();

    private static BoardNode Only(MarketState state) => state.Snapshot(Pulse).Nodes.Single();

    // ── the decision ──

    [Test]
    public void A_node_free_for_the_notice_is_told_idle_at_the_bound_and_not_before()
    {
        var idle = Decide(Noticing(nodes: [FreeNode()])).Single();
        Assert.That((idle.Schema, idle.Type, idle.TenantId), Is.EqualTo(("mark-node-idle", "MarkNodeIdle", "operator")), "on the node's account's route, as mark-node-lost");
        Assert.That(idle.Data.ToJsonString(), Is.EqualTo("""{"TenantId":"operator","Node":"lab-n-1","Since":"2026-10-24T07:50:00.0000000Z"}"""));
        Assert.That(Decide(Noticing(nodes: [FreeNode(since: Free.AddMilliseconds(1))])), Is.Empty, "a millisecond short of the notice");
        Assert.That(Decide(Noticing(nodes: [FreeNode("n-1"), FreeNode("n-2", Now.AddSeconds(-10))])).Single().Data["Node"]!.GetValue<string>(), Is.EqualTo("lab-n-1"), "each node by its own wait");
        Assert.That(Decide(Noticing(nodes: [FreeNode() with { TenantId = "fleet-001", Status = "open" }])).Single().TenantId, Is.EqualTo("fleet-001"), "a node of the fleet, once opened");
    }

    [Test]
    public void Nothing_is_told_idle_while_the_setting_is_off()
    {
        Assert.That(Decide(Noticing(nodes: [FreeNode()], seconds: 0)), Is.Empty, "0 is off");
        Assert.That(Decide(Noticing(nodes: [FreeNode()], seconds: null)), Is.Empty, "a board that names none");
    }

    [Test]
    public void A_node_not_up_without_a_key_off_the_market_busy_or_already_idle_is_not_told_idle()
    {
        Assert.Multiple(() =>
        {
            Assert.That(Decide(Noticing(nodes: [FreeNode() with { State = "lost", HeardAt = Now.AddMinutes(-5) }])), Is.Empty, "not up");
            Assert.That(Schemas(Decide(Noticing(nodes: [FreeNode() with { HeardAt = Now.AddMinutes(-5) }]))), Is.EqualTo(new[] { "mark-node-lost" }), "lost on this read");
            Assert.That(Schemas(Decide(Noticing(nodes: [FreeNode() with { HoldsKey = false }]))), Is.EqualTo(new[] { "mark-node-lost" }), "holds no key");
            Assert.That(Decide(Noticing(nodes: [FreeNode() with { Status = "closed" }])), Is.Empty, "closed");
            Assert.That(Decide(Noticing(nodes: [FreeNode() with { Status = "onboarded" }])), Is.Empty, "not opened yet");
            Assert.That(Decide(Noticing([Placed()], [FreeNode()])), Is.Empty, "an order is placed on it");
            Assert.That(Decide(Noticing(nodes: [FreeNode()]), inFlight: [new Placement("o-9", "n-1", "gpu-0", Now)]), Is.Empty, "a placement is in flight to it");
            Assert.That(Decide(Noticing(nodes: [FreeNode() with { IdleSince = Free }])), Is.Empty, "told idle already: once a stretch");
            Assert.That(Decide(Noticing(nodes: [Node()])), Is.Empty, "market-pm never saw it free");
        });
    }

    [Test]
    public void A_node_given_an_order_on_this_very_read_is_not_told_idle()
    {
        Assert.That(Schemas(Decide(Noticing([Queued()], [FreeNode()]))), Is.EqualTo(new[] { "place-job" }));
        Assert.That(Schemas(Decide(Noticing([Queued()], [FreeNode("n-1"), FreeNode("n-2")]))), Is.EqualTo(new[] { "place-job", "mark-node-idle" }), "the other free node is");
    }

    [Test]
    public void The_idle_commands_id_is_the_node_and_the_since_the_same_on_every_read_of_a_stretch_and_another_for_the_next()
    {
        var board = Noticing(nodes: [FreeNode()]);
        var first = Decide(board).Single();
        var again = MarketDecisions.Decide(board, Now.AddSeconds(30), Trusted, [], Rules).Single();
        Assert.That((again.Id, again.Data.ToJsonString()), Is.EqualTo((first.Id, first.Data.ToJsonString())), "a second send is the same command: one a stretch");
        Assert.That(Decide(Noticing(nodes: [FreeNode(since: Free.AddHours(-1))])).Single().Id, Is.Not.EqualTo(first.Id), "another stretch, another command");
        Assert.That(Decide(Noticing(nodes: [FreeNode("n-2")])).Single().Id, Is.Not.EqualTo(first.Id), "another node");
    }

    [Test]
    public void An_idle_node_an_order_is_placed_on_is_told_active_once_a_stretch()
    {
        var idle = FreeNode() with { IdleSince = Free };
        var active = Decide(Noticing([Placed()], [idle])).Single();
        Assert.That((active.Schema, active.Type, active.TenantId), Is.EqualTo(("mark-node-active", "MarkNodeActive", "operator")));
        Assert.That(active.Data.ToJsonString(), Is.EqualTo("""{"TenantId":"operator","Node":"lab-n-1"}"""));
        Assert.That(MarketDecisions.Decide(Noticing([Placed()], [idle]), Now.AddSeconds(30), Trusted, [], Rules).Single().Id, Is.EqualTo(active.Id), "the same command on a second read");
        Assert.That(Decide(Noticing([Placed()], [idle with { IdleSince = Free.AddHours(1) }])).Single().Id, Is.Not.EqualTo(active.Id), "its id is the stretch it ends");
        Assert.That(Decide(Noticing([Placed()], [idle], seconds: 0)).Single().Schema, Is.EqualTo("mark-node-active"), "a stretch told before the setting went off still ends");

        Assert.That(Decide(Noticing([], [idle])), Is.Empty, "idle and still free: nothing more");
        Assert.That(Decide(Noticing([Placed()], [idle with { IdleSince = null }])), Is.Empty, "its end folded (NodeIdleEndedV1): nothing more, and never idle with an order on it");
        Assert.That(Schemas(Decide(Noticing([Queued()], [idle]))), Is.EqualTo(new[] { "place-job" }), "active once the order is placed on it, not while the placement is sent");
        Assert.That(Schemas(Decide(Noticing([Placed()], [idle with { HeardAt = Now.AddMinutes(-5) }]))), Is.EqualTo(new[] { "mark-node-lost", "fail-job" }), "lost: the market ends its stretch itself");
    }

    [Test]
    public void An_idle_node_an_order_ran_on_between_two_reads_is_told_active_and_one_read_idle_off_the_board_keeps_its_stretch()
    {
        var idle = FreeNode() with { IdleSince = Free };
        var ran = Decide(Noticing([], [idle with { FreeSince = Free.AddMinutes(5), OrderLeftAt = Free.AddMinutes(5) }])).Single();
        Assert.That(ran.Schema, Is.EqualTo("mark-node-active"), "an order came and went: it left the node free later than the stretch says, so the stretch is over");
        Assert.That(ran.Id, Is.EqualTo(Decide(Noticing([Placed()], [idle])).Single().Id), "the same command as an order still on it: its id is the stretch it ends");
        Assert.That(Decide(Noticing([], [idle with { OrderLeftAt = Free.AddMilliseconds(900) }])), Is.Empty, "the read model keeps the since to the millisecond: within a second it is the same moment");
        Assert.That(Decide(Noticing([], [idle with { FreeSince = Free.AddMinutes(5) }])), Is.Empty, "free-since alone, moved by a start or a gap, is no order: the stretch stands");

        var gap = new MarketState();
        gap.Load(Of([], [Node()]), Free);
        gap.Watch(Free.AddMinutes(5));
        gap.Load(Of([], [Node() with { IdleSince = Free }]), Free.AddMinutes(6));
        Assert.That((Only(gap).FreeSince, Only(gap).IdleSince, Only(gap).OrderLeftAt), Is.EqualTo(((DateTime?)Free.AddMinutes(5), (DateTime?)Free, (DateTime?)null)));
        Assert.That(MarketDecisions.Decide(gap.Snapshot(Pulse) with { IdleNoticeSeconds = Notice }, Now, Trusted, [], Rules), Is.Empty,
            "a stretch learnt off the board after a gap moved free-since is not ended: no order left the node");
        gap.Apply(new MarketChange.OrderQueued(Queued()), Now);
        gap.Apply(new MarketChange.OrderPlaced(Queued().Order, "n-1", "gpu-0", Now), Now);
        gap.Apply(new MarketChange.OrderEnded(Queued().Order), Now.AddSeconds(5));
        Assert.That(Schemas(MarketDecisions.Decide(gap.Snapshot(Pulse) with { IdleNoticeSeconds = Notice }, Now.AddSeconds(6), Trusted, [], Rules)), Is.EqualTo(new[] { "mark-node-active" }),
            "an order that came and went is seen leaving, and ends it");

        var state = new MarketState();
        state.Load(Of([], [Node() with { IdleSince = Free }]), Now);
        Assert.That(Only(state).FreeSince, Is.EqualTo(Free), "a node the board says idle has been free since then: a start never reads as an order since");
        Assert.That(MarketDecisions.Decide(state.Snapshot(Pulse) with { IdleNoticeSeconds = Notice }, Now, Trusted, [], Rules), Is.Empty, "told already: nothing more after a restart");
        state.Watch(Now.AddMinutes(30));
        Assert.That(Only(state).FreeSince, Is.EqualTo(Free), "and a gap in the subscription leaves a told stretch as it is");
    }

    [Test]
    public void A_stretch_the_market_told_is_asked_of_the_accounts_component_until_it_records_what_came_of_it()
    {
        var state = new MarketState();
        state.Load(Of([], [Node()]), Now);
        Assert.That(MarketDecisions.Decide(state.Snapshot(Pulse), Now, Trusted, [], Rules), Is.Empty);

        state.Apply(new MarketChange.NodeIdled("n-1", Free), Now);
        var asked = MarketDecisions.Decide(state.Snapshot(Pulse), Now, Trusted, [], Rules).Single();
        Assert.That((asked.Schema, asked.Type, asked.TenantId), Is.EqualTo(("send-idle-node-email", "SendIdleNodeEmail", "operator")), "on the node's account's route");
        Assert.That(asked.Data.ToJsonString(), Is.EqualTo("""{"TenantId":"operator","Node":"lab-n-1","Since":"2026-10-24T07:50:00.0000000Z"}"""));
        Assert.That(MarketDecisions.Decide(state.Snapshot(Pulse), Now.AddSeconds(30), Trusted, [], Rules).Single().Id, Is.EqualTo(asked.Id), "the same command until the API takes it: its id is the node and the stretch");

        state.Apply(new MarketChange.NodeStatus("n-1", "closed", null), Now.AddSeconds(40));
        Assert.That(Schemas(MarketDecisions.Decide(state.Snapshot(Pulse), Now.AddSeconds(41), Trusted, [], Rules)), Does.Contain("send-idle-node-email"), "closed since: the machine sat idle, and its people are still owed the word");

        Assert.That(state.IdleMailAsked("operator", "lab-n-1", Free.AddSeconds(1), Now.AddSeconds(42)), Is.False, "another stretch's answer moves nothing");
        Assert.That(state.IdleMailAsked("operator", "lab-n-1", Free, Now.AddSeconds(42)), Is.True);
        Assert.That(Schemas(MarketDecisions.Decide(state.Snapshot(Pulse), Now.AddMinutes(5), Trusted, [], Rules)), Does.Not.Contain("send-idle-node-email"), "taken by the API: not asked again when its resend window lapses");
        Assert.That(MarketTimes.NextDue(state.Snapshot(Pulse), Now.AddMinutes(5), Trusted, Rules), Is.EqualTo(Now.AddSeconds(42) + IdleMail.Again), "the clock wakes it to ask again");
        Assert.That(MarketDecisions.Decide(state.Snapshot(Pulse), Now.AddSeconds(42) + IdleMail.Again, Trusted, [], Rules).Single(c => c.Schema == MarketDecisions.IdleEmailSchema).Id, Is.EqualTo(asked.Id),
            "nothing recorded ten minutes on (the mail provider decided nothing): the same command again");

        Assert.That(state.Apply(new MarketChange.IdleMailSettled("operator", "lab-n-1", Free.AddHours(1)), Now.AddMinutes(11)), Is.False, "another stretch's email");
        Assert.That(state.Apply(new MarketChange.IdleMailSettled("OPERATOR", "lab-n-1", Free.AddMilliseconds(300)), Now.AddMinutes(11)), Is.True, "sent or refused for good, the stretch to the second");
        Assert.That(Schemas(MarketDecisions.Decide(state.Snapshot(Pulse), Now.AddHours(1), Trusted, [], Rules)), Does.Not.Contain("send-idle-node-email"), "recorded: nothing more is asked");
        state.Apply(new MarketChange.NodeIdled("n-1", Free), Now.AddHours(1));
        Assert.That(Only(state).Mail, Is.Null, "the same stretch heard again owes nothing");
    }

    [Test]
    public void An_email_nobody_records_is_asked_for_two_hours_and_no_longer()
    {
        var state = new MarketState();
        state.Load(Of([], [Node()]), Now);
        state.Apply(new MarketChange.NodeIdled("n-1", Free), Now);
        state.IdleMailAsked("operator", "lab-n-1", Free, Now + IdleMail.For - TimeSpan.FromMinutes(5));

        Assert.That(MarketTimes.NextDue(state.Snapshot(Pulse), Now.AddHours(1), Trusted, Rules), Is.Null, "the next ask would fall past the two hours: the clock wakes for nothing");
        Assert.That(Schemas(MarketDecisions.Decide(state.Snapshot(Pulse), Now + IdleMail.For + TimeSpan.FromMinutes(6), Trusted, [], Rules)), Does.Not.Contain("send-idle-node-email"), "an account with nobody to email records nothing, and is not asked for ever");
    }

    [Test]
    public void A_stretch_an_alignment_shows_is_not_emailed_again_and_one_heard_is_kept_across_it()
    {
        var state = new MarketState();
        state.Load(Of([], [Node() with { IdleSince = Free }]), Now);
        Assert.That(Only(state).Mail, Is.Null, "told before market-pm watched: a restart mails nobody a second time");

        state.Apply(new MarketChange.NodeIdleEnded("n-1"), Now.AddSeconds(5));
        var heard = Now.AddSeconds(10);
        state.Apply(new MarketChange.NodeIdled("n-1", heard), heard);
        state.IdleMailAsked("operator", "lab-n-1", heard, heard);
        state.Load(Of([], [Node() with { IdleSince = heard }]), Now.AddSeconds(15));
        state.Apply(new MarketChange.NodeIdled("n-1", heard), Now.AddSeconds(15));
        Assert.That(Only(state).Mail, Is.EqualTo(new IdleMail(heard, heard + IdleMail.For, heard + IdleMail.Again)), "an alignment, and the event folded onto it again, keep what is owed and when it is asked next");

        state.Apply(new MarketChange.IdleMailSettled("operator", "lab-n-1", heard), Now.AddSeconds(16));
        state.Load(Of([], [Node() with { IdleSince = heard }]), Now.AddSeconds(30));
        state.Apply(new MarketChange.NodeIdled("n-1", heard), Now.AddSeconds(30));
        Assert.That(Only(state).Mail, Is.Null, "recorded, then the alignment's second read folds the stretch's event again: it is not asked a second time");

        state.Apply(new MarketChange.NodeIdleEnded("n-1"), Now.AddSeconds(40));
        state.Apply(new MarketChange.NodeIdled("n-1", Now.AddSeconds(50)), Now.AddSeconds(50));
        state.Apply(new MarketChange.NodeIdleEnded("n-1"), Now.AddSeconds(55));
        Assert.That(Only(state).Mail, Is.Null, "an order placed before the email was recorded: the stretch is over, and nothing is owed");
    }

    [Test]
    public void The_accounts_components_record_of_an_email_is_read_off_its_streams()
    {
        var meta = System.Text.Encoding.UTF8.GetBytes("""{"$correlationId":"7C1E2D3F-4a5b-4c6d-8e9f-0a1b2c3d4e5f","$applies":"2026-10-24T08:30:00Z"}""");
        var data = System.Text.Encoding.UTF8.GetBytes("""{"Node":"lab-a","Since":"2026-10-24T07:50:00Z","MemberId":"m-1","StillOwed":0,"EmailedAt":"2026-10-24T08:30:00Z"}""");
        foreach (var (type, stream) in new[] { ("IdleNodeEmailedV1", "WindletAccounting-Collaborating-7c1e2d3f-4a5b-4c6d-8e9f-0a1b2c3d4e5f"), ("IdleNodeEmailRejectedV1", "WindletAccounting-ManagingAccount-7c1e2d3f-4a5b-4c6d-8e9f-0a1b2c3d4e5f") })
            Assert.That(MarketEvents.Read(type, stream, data, meta), Is.EqualTo(new MarketChange.IdleMailSettled("7c1e2d3f-4a5b-4c6d-8e9f-0a1b2c3d4e5f", "lab-a", Free)), type);
        Assert.That(MarketEvents.Read("IdleNodeEmailedV1", "WindletAccounting-Collaborating-x", System.Text.Encoding.UTF8.GetBytes("""{"Node":"lab-a"}"""), meta), Is.Null, "no stretch named");
        var waiting = System.Text.Encoding.UTF8.GetBytes("""{"Node":"lab-a","Since":"2026-10-24T07:50:00Z","MemberId":"m-1","StillOwed":1,"EmailedAt":"2026-10-24T08:30:00Z"}""");
        Assert.That(MarketEvents.Read("IdleNodeEmailedV1", "WindletAccounting-Collaborating-x", waiting, meta), Is.Null, "another of the workspace's people still waits: the stretch is asked again");
    }

    // ── the clock ──

    [Test]
    public void The_clock_names_the_moment_a_free_nodes_notice_ends_and_idle_is_decided_on_it()
    {
        var board = Noticing(nodes: [FreeNode(since: Now.AddSeconds(-100))]);
        var due = MarketTimes.NextDue(board, Now, null, Rules);
        Assert.That(due, Is.EqualTo(Now.AddSeconds(500)));
        Assert.That(MarketDecisions.Decide(board, due!.Value.AddMilliseconds(-1), null, [], Rules), Is.Empty, "a millisecond before");
        Assert.That(MarketDecisions.Decide(board, due.Value, null, [], Rules).Single().Schema, Is.EqualTo("mark-node-idle"));

        Assert.Multiple(() =>
        {
            Assert.That(MarketTimes.NextDue(board with { IdleNoticeSeconds = 0 }, Now, null, Rules), Is.Null, "off");
            Assert.That(MarketTimes.NextDue(board with { IdleNoticeSeconds = null }, Now, null, Rules), Is.Null, "none named");
            Assert.That(MarketTimes.NextDue(Noticing(nodes: [FreeNode(since: Now.AddSeconds(-100)) with { IdleSince = Now.AddHours(-1) }]), Now, null, Rules), Is.Null, "idle already");
            Assert.That(MarketTimes.NextDue(Noticing([Placed()], [FreeNode(since: Now.AddSeconds(-100))]), Now, null, Rules), Is.Null, "an order is placed on it");
            Assert.That(MarketTimes.NextDue(Noticing(nodes: [FreeNode(since: Now.AddSeconds(-100)) with { Status = "closed" }]), Now, null, Rules), Is.Null, "off the market");
            Assert.That(MarketTimes.NextDue(Noticing(nodes: [FreeNode(since: Now.AddSeconds(-100)) with { State = "lost" }]), Now, null, Rules), Is.Null, "not up");
            Assert.That(MarketTimes.NextDue(Noticing(nodes: [FreeNode()]), Now, null, Rules), Is.Null, "already due: decided now, not slept on");
            Assert.That(MarketTimes.NextDue(Noticing(nodes: [FreeNode("n-1", Now.AddSeconds(-100)), FreeNode("n-2", Now.AddSeconds(-400))]), Now, null, Rules), Is.EqualTo(Now.AddSeconds(200)), "the first of them");
        });
    }

    // ── the folds ──

    [Test]
    public void A_node_first_seen_at_an_alignment_is_free_from_then_and_keeps_that_across_the_next_with_the_boards_idle_since()
    {
        var state = new MarketState();
        state.Load(Of([], [Node()]), Now);
        Assert.That((Only(state).FreeSince, Only(state).IdleSince), Is.EqualTo(((DateTime?)Now, (DateTime?)null)), "it counts from when market-pm started watching");

        state.Load(Of([], [Node() with { IdleSince = Now.AddSeconds(5) }]), Now.AddSeconds(15));
        Assert.That((Only(state).FreeSince, Only(state).IdleSince), Is.EqualTo(((DateTime?)Now, (DateTime?)Now.AddSeconds(5))), "free-since is market-pm's own and kept; idle-since is the board's");
        state.Load(Of([], [Node(), Node("n-2")]), Now.AddSeconds(30));
        var nodes = state.Snapshot(Pulse).Nodes.ToDictionary(n => n.NodeId, n => (n.FreeSince, n.IdleSince));
        Assert.That(nodes["n-1"], Is.EqualTo(((DateTime?)Now.AddSeconds(30), (DateTime?)null)),
            "the stretch the board no longer names ended unseen: the node counts from this read, never from the since of the stretch that ended, which the market takes for that one told again");
        Assert.That(nodes["n-2"].FreeSince, Is.EqualTo(Now.AddSeconds(30)), "a node this read brings counts from this read");
    }

    [Test]
    public void A_node_is_free_from_when_the_order_placed_on_it_ends_is_requeued_off_it_or_is_deleted()
    {
        var state = new MarketState();
        state.Load(Of([Placed("o-1"), Placed("o-2", device: "gpu-1"), Placed("o-3", device: "gpu-2")], [Node()]), Now);

        Assert.That(state.Apply(new MarketChange.OrderEnded("o-1"), Now.AddSeconds(10)), Is.True);
        Assert.That(Only(state).FreeSince, Is.EqualTo(Now.AddSeconds(10)), "ended");
        Assert.That(state.Apply(new MarketChange.OrderEnded("o-1"), Now.AddSeconds(99)), Is.False);
        Assert.That(Only(state).FreeSince, Is.EqualTo(Now.AddSeconds(10)), "delivered again: as once");

        Assert.That(state.Apply(new MarketChange.OrderRequeued("o-2", "n-1", 2, Now.AddSeconds(20)), Now.AddSeconds(21)), Is.True);
        Assert.That(Only(state).FreeSince, Is.EqualTo(Now.AddSeconds(20)), "requeued off it, at the event's own time");
        Assert.That(state.Apply(new MarketChange.OrderRequeued("o-2", "n-1", 2, Now.AddSeconds(20)), Now.AddSeconds(99)), Is.False);

        Assert.That(state.Apply(new MarketChange.Deleted("o-3", null), Now.AddSeconds(30)), Is.True);
        Assert.That(Only(state).FreeSince, Is.EqualTo(Now.AddSeconds(30)), "deleted");

        state.Apply(new MarketChange.OrderQueued(Queued("o-4")), Now.AddSeconds(40));
        state.Apply(new MarketChange.OrderEnded("o-4"), Now.AddSeconds(50));
        Assert.That(Only(state).FreeSince, Is.EqualTo(Now.AddSeconds(30)), "an order that was on no node frees none");
    }

    [Test]
    public void A_node_is_free_from_when_it_comes_up_and_from_when_it_is_opened_each_a_set()
    {
        var state = new MarketState();
        state.Load(Of([], [Node(state: "lost") with { Status = "closed" }]), Now);

        Assert.That(state.Apply(new MarketChange.NodeState("n-1", "up"), Now.AddSeconds(10)), Is.True);
        Assert.That(Only(state).FreeSince, Is.EqualTo(Now.AddSeconds(10)), "up");
        Assert.That(state.Apply(new MarketChange.NodeState("n-1", "up"), Now.AddSeconds(99)), Is.False, "up already: nothing, its wait is not started again");

        Assert.That(state.Apply(new MarketChange.NodeStatus("n-1", "open", null), Now.AddSeconds(20)), Is.True);
        Assert.That(Only(state).FreeSince, Is.EqualTo(Now.AddSeconds(20)), "opened");
        Assert.That(state.Apply(new MarketChange.NodeStatus("n-1", "open", null), Now.AddSeconds(99)), Is.False, "open already");

        state.Apply(new MarketChange.OrderQueued(Queued()), Now.AddSeconds(30));
        state.Apply(new MarketChange.OrderPlaced("o-1", "n-1", "gpu-0"), Now.AddSeconds(30));
        state.Apply(new MarketChange.OrderRequeued("o-1", "n-1", 2, Now.AddSeconds(15)), Now.AddSeconds(31));
        Assert.That(Only(state).FreeSince, Is.EqualTo(Now.AddSeconds(20)), "a time before what freed it last never takes it back");
    }

    [Test]
    public void The_markets_idle_events_set_and_clear_the_stretch_and_closing_retiring_or_losing_the_node_clears_it_too()
    {
        var state = new MarketState();
        state.Load(Of([], [Node()]), Now);
        var since = Now.AddSeconds(-Notice);

        Assert.That(state.Apply(new MarketChange.NodeIdled("n-1", since), Now), Is.True);
        Assert.That(state.Apply(new MarketChange.NodeIdled("n-1", since), Now), Is.False, "a set: delivered again, nothing");
        Assert.That(Only(state).IdleSince, Is.EqualTo(since));
        Assert.That(state.Apply(new MarketChange.NodeIdleEnded("n-1"), Now), Is.True);
        Assert.That(state.Apply(new MarketChange.NodeIdleEnded("n-1"), Now), Is.False);
        Assert.That(Only(state).IdleSince, Is.Null);
        Assert.That(state.Apply(new MarketChange.NodeIdled("n-9", since), Now), Is.False, "a node not supervised");

        foreach (var ends in new MarketChange[] { new MarketChange.NodeStatus("n-1", "closed", null), new MarketChange.NodeStatus("n-1", "retired", false), new MarketChange.NodeState("n-1", "lost") })
        {
            state.Load(Of([], [Node() with { IdleSince = since }]), Now);
            Assert.That(state.Apply(ends, Now), Is.True);
            Assert.That(Only(state).IdleSince, Is.Null, $"{ends}: the market ends the stretch with no event of its own");
        }

        state.Load(Of([], [Node() with { IdleSince = since }]), Now);
        state.Apply(new MarketChange.NodeStatus("n-1", "onboarded", true), Now);
        state.Apply(new MarketChange.NodeState("n-1", "up"), Now);
        Assert.That(Only(state).IdleSince, Is.EqualTo(since), "neither ends a stretch");
    }

    [Test]
    public void A_deleted_node_takes_its_free_since_with_it_and_a_gap_in_the_subscription_starts_every_wait_again()
    {
        var state = new MarketState();
        state.Load(Of([], [Node("n-1"), Node("n-2")]), Now);
        state.Apply(new MarketChange.Deleted(null, "n-1"), Now.AddSeconds(5));
        Assert.That(Only(state).NodeId, Is.EqualTo("n-2"));

        state.Watch(Now.AddMinutes(30));
        Assert.That(Only(state).FreeSince, Is.EqualTo(Now.AddMinutes(30)), "what was placed and ended while it was not subscribed was not seen: it counts from the confirmation");
        new MarketState().Watch(Now);
    }

    [Test]
    public void The_queue_wait_is_folded_as_a_set_from_its_event_and_read_off_the_board()
    {
        var state = new MarketState();
        state.Load(Of() with { QueueWaitSeconds = 900 }, Now);
        Assert.That(state.Snapshot(Pulse).QueueWaitSeconds, Is.EqualTo(900));
        Assert.That(state.Apply(new MarketChange.QueueWait(3600), Now), Is.True);
        Assert.That(state.Snapshot(Pulse).QueueWaitSeconds, Is.EqualTo(3600), "the decision follows the event at once, with no read (Windlet.Ui#278)");
        Assert.That(state.Apply(new MarketChange.QueueWait(3600), Now), Is.False, "the same value again changes nothing");
    }

    [Test]
    public void The_idle_notice_is_folded_as_a_set_from_its_event_and_read_off_the_board()
    {
        var state = new MarketState();
        Assert.That(state.Apply(new MarketChange.IdleNotice(900), Now), Is.True);
        Assert.That(state.Snapshot(Pulse).IdleNoticeSeconds, Is.EqualTo(900), "the decision follows the event at once, with no read");
        Assert.That(state.Apply(new MarketChange.IdleNotice(900), Now), Is.False, "the same value again changes nothing");
        state.Load(Of(), Now);
        Assert.That(state.Snapshot(Pulse).IdleNoticeSeconds, Is.Null, "a board read before the index had it names none");
        state.Apply(new MarketChange.IdleNotice(900), Now);
        Assert.That(state.Snapshot(Pulse).IdleNoticeSeconds, Is.EqualTo(900), "folded again after the read, as every event since live is");
        state.Load(Of() with { IdleNoticeSeconds = 300 }, Now);
        Assert.That(state.Snapshot(Pulse).IdleNoticeSeconds, Is.EqualTo(300));
        state.Apply(new MarketChange.IdleNotice(0), Now);
        Assert.That(state.Snapshot(Pulse).TellsIdle, Is.False, "set to 0: off");
    }

    // ── what is read ──

    [Test]
    public void The_board_names_each_nodes_idle_since_and_the_notice_in_its_settings()
    {
        var bare = Board.Parse(BoardJson(), out _)!;
        Assert.That((bare.Nodes[0].IdleSince, bare.Nodes[0].FreeSince, bare.IdleNoticeSeconds, bare.TellsIdle), Is.EqualTo(((DateTime?)null, (DateTime?)null, (int?)null, false)),
            "a board that says neither: no node idle, nothing told idle; free-since is never on the wire");

        var json = JsonNode.Parse(BoardJson())!;
        json["nodes"]![0]!["idle_since"] = "2026-10-24T07:50:00Z";
        json["settings"] = new JsonObject { ["market_idle_node_seconds"] = 600 };
        var board = Board.Parse(json.ToJsonString(), out _)!;
        Assert.That((board.Nodes[0].IdleSince, board.IdleNoticeSeconds, board.TellsIdle), Is.EqualTo(((DateTime?)Free, (int?)600, true)));
        json["nodes"]![0]!["idle_since"] = null;
        json["settings"]!["market_idle_node_seconds"] = 0;
        board = Board.Parse(json.ToJsonString(), out _)!;
        Assert.That((board.Nodes[0].IdleSince, board.TellsIdle), Is.EqualTo(((DateTime?)null, false)));
    }

    [Test]
    public void The_markets_idle_events_and_the_platforms_notice_setting_are_read()
    {
        const string hosting = "WindletMarket-Hosting-n-1";
        static MarketChange? Read(string type, string stream, string data) =>
            MarketEvents.Read(type, stream, Encoding.UTF8.GetBytes(data), Encoding.UTF8.GetBytes(MarketEventsTests.Meta("n-1", "operator").ToJsonString()));

        Assert.That(Read("NodeIdledV1", hosting, """{"Since":"2026-10-24T07:50:00.0000000Z","IdledAt":"2026-10-24T08:00:00Z"}"""), Is.EqualTo(new MarketChange.NodeIdled("n-1", Free)));
        Assert.That(Read("NodeIdleEndedV1", hosting, """{"EndedAt":"2026-10-24T08:05:00Z"}"""), Is.EqualTo(new MarketChange.NodeIdleEnded("n-1")));

        var settings = MarketEvents.SettingsStream("platform-001");
        MarketChange? Set(string value) => Read("PlatformSettingSetV1", settings, $$"""{"Name":"market.idle_node_seconds","Value":"{{value}}","SetAt":"2026-10-24T08:00:00Z"}""");
        Assert.That(Set("900"), Is.EqualTo(new MarketChange.IdleNotice(900)));
        Assert.That(Set("0"), Is.EqualTo(new MarketChange.IdleNotice(0)), "off");
        Assert.That(Set("soon"), Is.Null, "not digits: nothing, what held holds");
        Assert.That(Set("-5"), Is.Null);
        Assert.That(Set(""), Is.Null);
    }
}
