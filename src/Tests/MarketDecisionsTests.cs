using Windlet.ProcessManagers.MarketPm;
using static Tests.Boards;

namespace Tests;

/// <summary>
/// The market's decisions off one board at one moment: nodes up and lost, orders placed, failed, asked to stop and ended, each
/// command with the fields the market's schema takes and an id made from what it is for.
/// </summary>
public class MarketDecisionsTests
{
    private static IReadOnlyList<string> Schemas(IEnumerable<MarketCommand> commands) => commands.Select(c => c.Schema).ToList();

    // ── nodes ──

    [Test]
    public void An_order_its_node_failed_is_placed_on_another_node_never_the_same_and_waits_its_deadline_from_when_it_was_queued_again()
    {
        var requeued = Queued(queued: Now.AddHours(-1), deadline: 600) with { Attempt = 2, RequeuedAt = Now.AddSeconds(-10), TriedNodes = new HashSet<string> { "n-1" } };
        Assert.That(Decide(Of([requeued], [Node("n-1")])), Is.Empty, "the node that failed it is free, yet never given it again; and it has waited 10s of its 600");

        var place = Decide(Of([requeued], [Node("n-1"), Node("n-2")])).Single();
        Assert.That((place.Schema, place.Data["NodeId"]!.GetValue<string>()), Is.EqualTo(("place-job", "n-2")));

        var late = requeued with { RequeuedAt = Now.AddSeconds(-600) };
        var fail = Decide(Of([late], [Node("n-1")])).Single();
        Assert.That((fail.Schema, fail.Data["Why"]!.GetValue<string>()), Is.EqualTo(("fail-job", "no-node-in-time")));
        Assert.That(fail.Id, Is.Not.EqualTo(Decide(Of([late with { Attempt = 1 }], [Node("n-1")])).Single().Id), "each attempt's decision is its own command");
    }

    [Test]
    public void While_own_nodes_only_holds_an_order_goes_only_to_a_node_of_its_own_account()
    {
        var order = Queued();
        var strangers = Node("n-1");
        var own = Node("n-2") with { TenantId = order.TenantId };
        Assert.That(Decide(Of([order], [strangers]) with { OwnNodesOnly = true }), Is.Empty, "another account's free node never takes it (spec#290)");
        var place = Decide(Of([order], [strangers, own]) with { OwnNodesOnly = true }).Single();
        Assert.That((place.Schema, place.Data["NodeId"]!.GetValue<string>()), Is.EqualTo(("place-job", "n-2")));
        Assert.That(Decide(Of([order], [strangers])).Single().Data["NodeId"]!.GetValue<string>(), Is.EqualTo("n-1"), "with the setting off, the market places it on any node");
    }

    [Test]
    public void An_order_by_its_accounts_own_card_goes_only_to_a_node_of_its_own_account_whatever_the_setting()
    {
        var order = Queued() with { Accepted = [new BoardOffer(BoardOffer.Own, 0m, ["NVIDIA H100 80GB HBM3"])] };
        var strangers = Node("n-1", devices: Device(memory: 80 * Gb, name: "NVIDIA H100 80GB HBM3"));
        var ownOther = Node("n-2", devices: Device(name: "NVIDIA L40S")) with { TenantId = order.TenantId };
        Assert.That(Decide(Of([order], [strangers, ownOther])), Is.Empty, "another account's H100 never takes it with the setting off, and its own L40S is not the card it named (spec#291)");
        var own = Node("n-3", devices: Device(memory: 80 * Gb, name: "NVIDIA H100 80GB HBM3")) with { TenantId = order.TenantId };
        var place = Decide(Of([order], [strangers, ownOther, own])).Single();
        Assert.That((place.Schema, place.Data["NodeId"]!.GetValue<string>(), place.Data["Offer"]!.GetValue<string>()), Is.EqualTo(("place-job", "n-3", BoardOffer.Own)));
    }

    [Test]
    public void A_node_heard_and_holding_a_key_comes_up()
    {
        var up = Decide(Of(nodes: [Node(state: "registered")])).Single();
        Assert.That((up.Schema, up.Type, up.TenantId), Is.EqualTo(("mark-node-up", "MarkNodeUp", "operator")));
        Assert.That(up.Data.ToJsonString(), Is.EqualTo("""{"TenantId":"operator","Node":"lab-n-1"}"""));
        Assert.That(Decide(Of(nodes: [Node(state: "lost")])).Single().Schema, Is.EqualTo("mark-node-up"), "a lost node heard again comes back");
    }

    [Test]
    public void A_node_without_a_key_or_heard_too_long_ago_does_not_come_up()
    {
        Assert.That(Decide(Of(nodes: [Node(state: "registered", key: false)])), Is.Empty);
        Assert.That(Decide(Of(nodes: [Node(state: "registered", heard: Now.AddSeconds(-91))])), Is.Empty);
        Assert.That(Decide(Of(nodes: [new BoardNode("n-1", "operator", "lab", "registered", true, null, [])])), Is.Empty, "never heard");
    }

    [Test]
    public void A_node_up_and_silent_past_the_bound_is_lost_while_the_telemetry_is_trusted()
    {
        var lost = Decide(Of(nodes: [Node(heard: Now.AddSeconds(-91))])).Single();
        Assert.That((lost.Schema, lost.Data.ToJsonString()), Is.EqualTo(("mark-node-lost", """{"TenantId":"operator","Node":"lab-n-1"}""")));
        Assert.That(Decide(Of(nodes: [new BoardNode("n-1", "operator", "lab", "up", true, null, [])])).Single().Schema, Is.EqualTo("mark-node-lost"), "never heard at all");
        Assert.That(Decide(Of(nodes: [Node(heard: Now.AddSeconds(-90))])), Is.Empty, "at the bound, not past it");
    }

    [Test]
    public void A_node_up_that_holds_no_key_is_lost_at_once_whatever_the_telemetry()
    {
        var retired = Of(nodes: [Node(key: false) with { Status = "retired" }]);
        var lost = MarketDecisions.Decide(retired, Now, null, [], Rules).Single();
        Assert.That((lost.Schema, lost.Data.ToJsonString(), lost.Why), Is.EqualTo(("mark-node-lost", """{"TenantId":"operator","Node":"lab-n-1"}""", "holds no key")));
        Assert.That(lost.Id, Is.EqualTo(MarketDecisions.Decide(retired, Now.AddMinutes(1), Now, [], Rules).Single().Id), "the same command on a second look");
        Assert.That(Schemas(Decide(Of([Placed()], [Node(key: false)]))), Is.EqualTo(new[] { "mark-node-lost", "fail-job" }), "a job on it fails on the same look");
        Assert.That(Decide(Of(nodes: [Node(state: "lost", key: false)])), Is.Empty, "lost already");
    }

    [Test]
    public void No_node_is_lost_until_the_telemetry_has_been_current_for_the_whole_bound()
    {
        var silent = Of(nodes: [Node(heard: Now.AddMinutes(-5))]);
        Assert.That(MarketDecisions.Decide(silent, Now, null, [], Rules), Is.Empty, "the telemetry stale or behind: silence says nothing");
        Assert.That(MarketDecisions.Decide(silent, Now, Now.AddSeconds(-89), [], Rules), Is.Empty, "current again, but not for long enough to have heard it");
        Assert.That(Schemas(MarketDecisions.Decide(silent, Now, Now.AddSeconds(-90), [], Rules)), Is.EqualTo(new[] { "mark-node-lost" }));
    }

    // ── orders on a node ──

    [Test]
    public void A_placed_order_whose_node_is_not_up_fails_and_one_whose_node_is_lost_now_fails_on_the_same_look()
    {
        var onLost = Decide(Of([Placed()], [Node(state: "lost", heard: Now.AddMinutes(-5))])).Single();
        Assert.That((onLost.Schema, onLost.Data.ToJsonString()), Is.EqualTo(("fail-job", """{"CorrelationId":"o-1","TenantId":"buyer","Why":"node-lost","NodeId":"n-1"}""")));
        Assert.That(Schemas(Decide(Of([Placed()], []))), Is.EqualTo(new[] { "fail-job" }), "its node gone from the board");
        Assert.That(Schemas(Decide(Of([Placed()], [Node(heard: Now.AddMinutes(-5))]))), Is.EqualTo(new[] { "mark-node-lost", "fail-job" }));
    }

    [Test]
    public void A_job_past_its_deadline_is_asked_to_stop_and_a_stop_not_confirmed_in_the_grace_is_ended()
    {
        var overdue = Decide(Of([Placed(started: Now.AddSeconds(-61), deadline: 60)], [Node()])).Single();
        Assert.That((overdue.Schema, overdue.Data.ToJsonString()), Is.EqualTo(("stop-overdue-job", """{"CorrelationId":"o-1","TenantId":"buyer"}""")));
        Assert.That(Decide(Of([Placed(started: Now.AddSeconds(-60), deadline: 60)], [Node()])), Is.Empty, "at its deadline, not past it");
        Assert.That(Decide(Of([Placed(started: Now.AddHours(-5))], [Node()])), Is.Empty, "no deadline, no stop");

        Assert.That(Decide(Of([Placed(started: Now.AddSeconds(-61), deadline: 60, stopping: Now.AddSeconds(-30))], [Node()])), Is.Empty, "asked, within the grace");
        var ended = Decide(Of([Placed(started: Now.AddSeconds(-61), deadline: 60, stopping: Now.AddSeconds(-31))], [Node()])).Single();
        Assert.That((ended.Schema, ended.Type), Is.EqualTo(("end-unconfirmed-stop", "EndUnconfirmedStop")));
    }

    // ── queued orders ──

    [Test]
    public void A_queued_order_is_placed_on_a_free_device_that_meets_its_floors()
    {
        var place = Decide(Of([Queued(version: "12.0")], [Node(devices: [Device("gpu-0", busy: true), Device("gpu-1", memory: 4 * Gb), Device("gpu-2", version: "11.8"), Device("gpu-3", api: "rocm"), Device("gpu-4")])])).Single();
        Assert.That((place.Schema, place.Type, place.TenantId), Is.EqualTo(("place-job", "PlaceJob", "buyer")));
        Assert.That(place.Data.ToJsonString(), Is.EqualTo("""{"CorrelationId":"o-1","TenantId":"buyer","NodeId":"n-1","Node":"lab-n-1","NodeTenantId":"operator","Device":"gpu-4"}"""));
    }

    [Test]
    public void A_queued_order_is_placed_on_the_smallest_free_device_that_meets_its_floors_whatever_the_node()
    {
        var whole = Node("n-1", devices: [Device("gpu-0", memory: 80 * Gb, version: "12.8")]);
        var split = Node("n-2", devices: [Device("MIG-big", memory: 40 * Gb, version: "12.8"), Device("MIG-small", memory: 10 * Gb, version: "12.8")]);
        string Where(BoardOrder order) => Decide(Of([order], [whole, split])).Single() is var c ? $"{c.Data["NodeId"]}/{c.Data["Device"]}" : "";
        Assert.That(Where(Queued()), Is.EqualTo("n-2/MIG-small"), "small takes an instance, not the whole card listed first");
        Assert.That(Where(Queued(memory: 24 * Gb, version: "12.8")), Is.EqualTo("n-2/MIG-big"), "medium the closest that holds it");
        Assert.That(Where(Queued(memory: 80 * Gb, version: "12.8")), Is.EqualTo("n-1/gpu-0"), "xlarge the only one that holds it");
    }

    [Test]
    public void A_card_short_of_a_floor_only_by_what_its_driver_keeps_takes_that_size()
    {
        var rtx5090 = Node("n-1", devices: [Device("gpu-0", memory: 34190917632, version: "13.0")]);
        var large = Queued(memory: 32 * Gb, version: "12.8");
        Assert.That(Decide(Of([large], [rtx5090])).Single().Data["Device"]!.GetValue<string>(), Is.EqualTo("gpu-0"), "an RTX 5090 reports 31.84 GiB and is a large card");
        var rtx4090 = Node("n-1", devices: [Device("gpu-0", memory: 25757220864, version: "12.8")]);
        Assert.That(Decide(Of([Queued(memory: 24 * Gb, version: "12.8")], [rtx4090])), Has.Count.EqualTo(1), "a 24 GB card at 23.99 GiB is a medium one");
        Assert.That(Decide(Of([large], [rtx4090])), Is.Empty, "and not a large one");
        Assert.That(Decide(Of([large], [Node("n-1", devices: [Device("gpu-0", memory: 32 * Gb * 97 / 100 - 1, version: "13.0")])])), Is.Empty, "3% short is the most a device may be");
    }

    [Test]
    public void No_node_keeps_a_card_for_a_larger_size_so_a_small_order_takes_a_large_card_when_it_is_the_only_free_one_that_fits()
    {
        var large = Node("n-1", devices: [Device("gpu-0", memory: 34190917632, version: "13.0")]);
        Assert.That(Decide(Of([Queued()], [large])).Single().Data["Device"]!.GetValue<string>(), Is.EqualTo("gpu-0"), "a small order takes the large card");
        Assert.That(Decide(Of([Queued(memory: 24 * Gb, version: "12.8")], [large])), Has.Count.EqualTo(1), "so does a medium one");
        var larger = Node("n-2", devices: [Device("gpu-0", memory: 48 * Gb, version: "13.0")]);
        Assert.That(Decide(Of([Queued()], [larger, large])).Single().Data["NodeId"]!.GetValue<string>(), Is.EqualTo("n-1"),
            "of two large cards the smaller that fits, whatever the node");
    }

    [Test]
    public void An_order_spills_onto_a_bigger_device_once_every_smaller_one_that_fits_is_taken()
    {
        var whole = Node("n-1", devices: [Device("gpu-0", memory: 80 * Gb, version: "12.8")]);
        var split = Node("n-2", devices: [Device("MIG-big", memory: 40 * Gb, version: "12.8"), Device("MIG-small", memory: 10 * Gb, version: "12.8")]);
        var smalls = Enumerable.Range(1, 4).Select(i => Queued($"o-{i}", queued: Now.AddSeconds(-20 + i))).ToList();
        Assert.That(Decide(Of(smalls, [whole, split])).Select(c => (c.Order, $"{c.Data["Device"]}")),
            Is.EqualTo(new[] { ("o-1", "MIG-small"), ("o-2", "MIG-big"), ("o-3", "gpu-0") }), "oldest first, each on the smallest still free; the fourth waits");
        Assert.That(Decide(Of([Queued()], [whole])).Single().Data["Device"]!.GetValue<string>(), Is.EqualTo("gpu-0"), "a whole card when nothing smaller is up");
    }

    [Test]
    public void An_order_with_a_host_memory_floor_is_placed_only_on_a_node_that_gives_a_job_that_much()
    {
        var large = Queued(memory: 32 * Gb, version: "12.8", hostMemory: 64 * Gb);
        BoardNode Card(string id, long? hostMemory) => Node(id, hostMemory: hostMemory, devices: [Device(memory: 48 * Gb, version: "12.8")]);
        Assert.That(Decide(Of([large], [Card("n-1", 31586676736), Card("n-2", null)])), Is.Empty, "29.4 GiB is under the floor; a node that says nothing gives none");
        var place = Decide(Of([large], [Card("n-1", 31586676736), Card("n-2", null), Card("n-3", 64 * Gb)])).Single();
        Assert.That(place.Data["NodeId"]!.GetValue<string>(), Is.EqualTo("n-3"));
        Assert.That(Decide(Of([Queued()], [Card("n-2", null)])).Single().Data["NodeId"]!.GetValue<string>(), Is.EqualTo("n-2"), "an order with no host floor takes any node");
    }

    [Test]
    public void A_node_whose_readings_name_no_host_memory_takes_no_order_with_a_host_floor()
    {
        var silent = Node("n-2", devices: [Device("gpu-0", memory: 32 * Gb, version: "12.8"), Device("gpu-1", memory: 32 * Gb, version: "12.8")]);
        Assert.That(Decide(Of([Queued("o-1", hostMemory: 16 * Gb)], [silent])), Is.Empty, "a build from before it said, held by the edge anyway");
        Assert.That(Decide(Of([Queued("o-2")], [silent])).Single().Data["NodeId"]!.GetValue<string>(), Is.EqualTo("n-2"), "an order with no host floor asks nothing of it");
    }

    [Test]
    public void A_node_takes_orders_only_while_the_host_memory_its_jobs_share_holds_their_floors_together()
    {
        var a100 = Node(hostMemory: 64 * Gb, devices: Enumerable.Range(0, 7).Select(i => Device($"mig-{i}", memory: 10 * Gb)).ToArray());
        var smalls = Enumerable.Range(1, 7).Select(i => Queued($"o-{i}", queued: Now.AddSeconds(-20 + i), hostMemory: 16 * Gb)).ToList();
        Assert.That(Decide(Of(smalls, [a100])).Select(c => c.Order), Is.EqualTo(new[] { "o-1", "o-2", "o-3", "o-4" }), "four of 16 GiB fill 64; three wait, seven slices free");

        var pool = Node(hostMemory: 32 * Gb, devices: [Device("gpu-0", memory: 32 * Gb, version: "12.8"), Device("gpu-1", memory: 32 * Gb, version: "12.8")]);
        var medium = Queued("o-2", memory: 24 * Gb, version: "12.8", hostMemory: 32 * Gb);
        Assert.That(Decide(Of([Placed("o-1", device: "gpu-0", hostMemory: 32 * Gb), medium], [pool])), Is.Empty, "the running medium holds the pool; gpu-1 is free");
        Assert.That(Decide(Of([medium], [pool])).Single().Data["Device"]!.GetValue<string>(), Is.EqualTo("gpu-0"), "once it ended");
        Assert.That(Decide(Of([Queued("o-1", hostMemory: 32 * Gb), medium], [pool]), inFlight: [new Placement("o-1", "n-1", "gpu-0", Now.AddSeconds(-2))]), Is.Empty,
            "a placement in flight holds its order's floor");
        Assert.That(Decide(Of([Placed("o-1", device: "gpu-0"), medium], [pool])).Single().Order, Is.EqualTo("o-2"), "an order queued before the floors holds none here");
        var other = Node("n-2", hostMemory: 32 * Gb, devices: [Device("gpu-0", memory: 32 * Gb, version: "12.8")]);
        Assert.That(Decide(Of([Placed("o-1", device: "gpu-0", hostMemory: 32 * Gb), medium], [pool, other])).Single().Data["NodeId"]!.GetValue<string>(), Is.EqualTo("n-2"),
            "another node's pool is its own");
    }

    [Test]
    public void A_device_is_given_once_whether_it_runs_a_live_order_is_placed_on_now_or_is_held_by_a_placement_in_flight()
    {
        var node = Node(devices: [Device("gpu-0"), Device("gpu-1")]);
        Assert.That(Decide(Of([Placed(device: "gpu-0"), Queued("o-2")], [node])).Single().Data["Device"]!.GetValue<string>(), Is.EqualTo("gpu-1"));
        var two = Decide(Of([Queued("o-1"), Queued("o-2"), Queued("o-3", queued: Now.AddSeconds(-5))], [node]));
        Assert.That(two.Select(c => (c.Order, c.Data["Device"]?.GetValue<string>())), Is.EqualTo(new[] { ("o-1", "gpu-0"), ("o-2", (string?)"gpu-1") }), "oldest first; the third waits");
        var held = Decide(Of([Queued("o-2")], [node]), inFlight: [new Placement("o-1", "n-1", "gpu-0", Now.AddSeconds(-2))]);
        Assert.That(held.Single().Data["Device"]!.GetValue<string>(), Is.EqualTo("gpu-1"));
    }

    [Test]
    public void An_order_with_a_placement_in_flight_is_not_placed_again_nor_failed()
    {
        var inFlight = new[] { new Placement("o-1", "n-1", "gpu-0", Now.AddSeconds(-2)) };
        Assert.That(Decide(Of([Queued(queued: Now.AddHours(-1))], [Node()]), inFlight: inFlight), Is.Empty);
    }

    [Test]
    public void No_order_is_placed_on_a_node_that_is_not_up_holds_no_key_or_is_lost_now()
    {
        Assert.That(Decide(Of([Queued()], [Node(state: "registered", key: false)])), Is.Empty);
        Assert.That(Schemas(Decide(Of([Queued()], [Node(key: false)]))), Is.EqualTo(new[] { "mark-node-lost" }), "up without a key: lost, never placed on");
        Assert.That(Schemas(Decide(Of([Queued()], [Node(heard: Now.AddMinutes(-5))]))), Is.EqualTo(new[] { "mark-node-lost" }));
    }

    [Test]
    public void An_order_is_placed_on_a_node_of_the_fleet_only_once_it_is_open_and_never_once_closed_or_retired()
    {
        foreach (var status in new[] { "onboarding", "onboarded", "closed", "retired" })
            Assert.That(Decide(Of([Queued()], [FleetNode(status)])), Is.Empty, status);
        var place = Decide(Of([Queued()], [FleetNode("closed", "n-1"), FleetNode("open", "n-2")])).Single();
        Assert.That((place.Schema, place.Data["NodeId"]!.GetValue<string>(), place.Data["NodeTenantId"]!.GetValue<string>()), Is.EqualTo(("place-job", "n-2", "fleet-001")));
        Assert.That(Decide(Of([Queued()], [Node() with { Status = "closed" }])), Is.Empty, "a node registered on an account and closed by the administrator");
    }

    [Test]
    public void A_queued_order_no_node_takes_fails_once_its_wait_is_over()
    {
        Assert.That(Decide(Of([Queued(queued: Now.AddSeconds(-899))])), Is.Empty);
        var failed = Decide(Of([Queued(queued: Now.AddSeconds(-900))])).Single();
        Assert.That(failed.Data.ToJsonString(), Is.EqualTo("""{"CorrelationId":"o-1","TenantId":"buyer","Why":"no-node-in-time"}"""));
        Assert.That(Schemas(Decide(Of([Queued(queued: Now.AddSeconds(-60), deadline: 60)]))), Is.EqualTo(new[] { "fail-job" }), "its DeadlineSeconds is its wait");
    }

    // ── ids ──

    [Test]
    public void The_same_decision_read_again_is_the_same_command_id_and_another_is_another()
    {
        var board = Of([Queued("o-1"), Placed("o-2", node: "n-2")], [Node(devices: [Device("gpu-0")])]);
        var first = Decide(board).Select(c => c.Id).ToList();
        Assert.That(Decide(board).Select(c => c.Id), Is.EqualTo(first));
        Assert.That(Decide(board).Select(c => c.Id).Distinct().Count(), Is.EqualTo(2));
        var elsewhere = Decide(Of([Queued("o-1")], [Node(devices: [Device("gpu-1")])])).Single();
        Assert.That(elsewhere.Id, Is.Not.EqualTo(Decide(board).First(c => c.Schema == "place-job").Id), "a placement on another device is another command");
        Assert.That(Guid.TryParse(elsewhere.Id, out _), Is.True);
    }

    [TestCase("12.4", "12.4", true)]
    [TestCase("13.0", "12.8", true)]
    [TestCase("12", "12.1", false)]
    [TestCase(null, null, true)]
    [TestCase(null, "12", false)]
    [TestCase("12.x", "12", false)]
    public void A_version_is_compared_part_by_part(string? offered, string? wanted, bool atLeast) =>
        Assert.That(Fit.VersionAtLeast(offered, wanted), Is.EqualTo(atLeast));

    private static BoardOrder QueuedDisk(string id, long disk) => Queued(id) with { DiskBytes = disk };

    [Test]
    public void An_order_with_a_disk_is_placed_only_where_the_nodes_free_disk_less_the_disks_it_keeps_holds_it()
    {
        var node = Node() with { FreeDiskBytes = 150 * Gb };
        Assert.That(Schemas(Decide(Of([QueuedDisk("o-1", 100 * Gb)], [node]))), Is.EqualTo(new[] { "place-job" }));
        Assert.That(Decide(Of([QueuedDisk("o-1", 200 * Gb)], [node])), Is.Empty, "more than the node has free");

        var keeping = Placed("o-0", device: "gpu-1", started: Now.AddMinutes(-1)) with { DiskBytes = 100 * Gb };
        var twoDevices = Node(devices: [Device("gpu-0"), Device("gpu-1", busy: true)]) with { FreeDiskBytes = 150 * Gb };
        Assert.That(Decide(Of([keeping, QueuedDisk("o-1", 100 * Gb)], [twoDevices])), Is.Empty, "a running order keeps its disk");
        Assert.That(Decide(Of([QueuedDisk("o-1", 40 * Gb)], [twoDevices])).Single().Schema, Is.EqualTo("place-job"));
    }

    [Test]
    public void The_disk_of_an_ended_order_is_kept_until_its_output_is_stored_or_failed()
    {
        var node = Node() with { FreeDiskBytes = 150 * Gb };
        var pending = new BoardOutput("o-0", "buyer", Now.AddMinutes(-1), "n-1", 100 * Gb);
        var board = Of([QueuedDisk("o-1", 100 * Gb)], [node]) with { Outputs = [pending] };
        Assert.That(Decide(board), Is.Empty);
        Assert.That(Schemas(Decide(Of([QueuedDisk("o-1", 100 * Gb)], [node]))), Is.EqualTo(new[] { "place-job" }), "once settled it is free again");
    }

    [Test]
    public void Nothing_is_placed_on_a_node_the_edge_holds_for_its_builds_contract()
    {
        Assert.That(Decide(Of([Queued()], [Node("n-1") with { Held = true }])), Is.Empty, "up and counted, never placed on");
        var place = Decide(Of([Queued()], [Node("n-1") with { Held = true }, Node("n-2")])).Single();
        Assert.That(place.Data["NodeId"]!.GetValue<string>(), Is.EqualTo("n-2"));
    }

    [Test]
    public void Nothing_is_placed_on_a_node_draining_to_upgrade_itself()
    {
        Assert.That(Decide(Of([Queued()], [Node("n-1") with { Draining = true }])), Is.Empty, "never started on a node about to restart");
        var place = Decide(Of([Queued()], [Node("n-1") with { Draining = true }, Node("n-2")])).Single();
        Assert.That((place.Schema, place.Data["NodeId"]!.GetValue<string>()), Is.EqualTo(("place-job", "n-2")));
    }

    [Test]
    public void An_order_that_asked_for_a_network_goes_only_to_a_node_that_offers_one_and_one_that_asked_for_none_goes_anywhere()
    {
        var sites = Queued() with { Network = "sites" };
        Assert.That(Decide(Of([sites], [Node("n-1")])), Is.Empty, "a node that said nothing offers nothing");

        var place = Decide(Of([sites], [Node("n-1"), Node("n-2") with { JobNetwork = true }])).Single();
        Assert.That((place.Schema, place.Data["NodeId"]!.GetValue<string>()), Is.EqualTo(("place-job", "n-2")));
        Assert.That(Schemas(Decide(Of([Queued()], [Node("n-1")]))), Is.EqualTo(new[] { "place-job" }));
    }

    [Test]
    public void An_order_that_asked_for_a_port_goes_only_to_a_node_that_offers_ports_and_a_network_alone_is_not_enough()
    {
        var lands = Queued() with { Land = true };
        Assert.That(Decide(Of([lands], [Node("n-1")])), Is.Empty, "no node offers landing");
        Assert.That(Schemas(Decide(Of([lands], [Node("n-1") with { JobLand = true }]))), Is.EqualTo(new[] { "place-job" }));
        Assert.That(Schemas(Decide(Of([Queued()], [Node("n-1")]))), Is.EqualTo(new[] { "place-job" }), "an order that did not ask goes anywhere");

        var port = Queued() with { Port = 8080 };
        Assert.That(Decide(Of([port], [Node("n-1"), Node("n-2") with { JobNetwork = true }])), Is.Empty, "a node that said nothing offers none, whatever else it offers");

        var place = Decide(Of([port], [Node("n-1"), Node("n-2") with { JobPort = true }])).Single();
        Assert.That((place.Schema, place.Data["NodeId"]!.GetValue<string>()), Is.EqualTo(("place-job", "n-2")));

        var both = Queued() with { Port = 8080, Network = "sites" };
        Assert.That(Decide(Of([both], [Node("n-1") with { JobPort = true }])), Is.Empty, "it asked for a network too");
        Assert.That(Schemas(Decide(Of([both], [Node("n-1") with { JobPort = true, JobNetwork = true }]))), Is.EqualTo(new[] { "place-job" }));
    }

    [Test]
    public void An_order_goes_only_to_a_node_whose_image_bound_holds_its_image_and_one_that_set_none_takes_any()
    {
        var image = Queued() with { ImageBytes = 9_050_000_000L };
        var small = Node("n-1") with { ImageBoundBytes = 8_000_000_000L };
        Assert.That(Decide(Of([image], [small])), Is.Empty, "never pulled minutes into a bound it cannot pass");

        var place = Decide(Of([image], [small, Node("n-2") with { ImageBoundBytes = 30_000_000_000L }])).Single();
        Assert.That((place.Schema, place.Data["NodeId"]!.GetValue<string>()), Is.EqualTo(("place-job", "n-2")));
        Assert.That(Decide(Of([image], [small, Node("n-3")])).Single().Data["NodeId"]!.GetValue<string>(), Is.EqualTo("n-3"), "no bound said: any image");
        Assert.That(Schemas(Decide(Of([Queued()], [small with { ImageBoundBytes = 1 }]))), Is.EqualTo(new[] { "place-job" }), "an image elsewhere is not sized");
    }

    [Test]
    public void An_order_with_node_floors_goes_only_to_a_node_that_meets_them_and_a_running_order_holds_the_image_room_it_fills()
    {
        var floored = Queued() with { ImageRoomFloorBytes = 50 * Gb, DownloadFloorBytesPerSecond = 15_000_000 };
        var meets = Node("n-2") with { ImageBoundBytes = 80 * Gb, ImageRoomBytes = 60 * Gb, DownloadBytesPerSecond = 20_000_000 };
        Assert.Multiple(() =>
        {
            Assert.That(Decide(Of([floored], [meets with { NodeId = "n-1", ImageRoomBytes = 5 * Gb }])), Is.Empty, "its engine's disk has 5 GB of room");
            Assert.That(Decide(Of([floored], [meets with { NodeId = "n-1", ImageBoundBytes = 25 * Gb }])), Is.Empty, "its image bound is the lower");
            Assert.That(Decide(Of([floored], [meets with { NodeId = "n-1", DownloadBytesPerSecond = 2_400_000 }])), Is.Empty, "its link is slower");
            Assert.That(Decide(Of([floored], [Node("n-1")])), Is.Empty, "a node that said nothing meets no floor");
            Assert.That(Decide(Of([floored], [Node("n-1"), meets])).Single().Data["NodeId"]!.GetValue<string>(), Is.EqualTo("n-2"));
            Assert.That(Schemas(Decide(Of([Queued()], [Node("n-1")]))), Is.EqualTo(new[] { "place-job" }), "an order with no floor is not checked");

            var full = Node("n-1", devices: [Device("gpu-0"), Device("gpu-1")]) with { ImageBoundBytes = 80 * Gb, ImageRoomBytes = 5 * Gb, DownloadBytesPerSecond = 20_000_000 };
            var second = Decide(Of([Placed(), floored with { Order = "o-2" }], [full])).Single(c => c.Schema == "place-job");
            Assert.That(second.Data["Device"]!.GetValue<string>(), Is.EqualTo("gpu-1"), "the room o-1's image fills holds while it runs");
        });
    }

    [Test]
    public void A_node_that_reports_no_free_disk_and_an_order_with_no_disk_are_not_checked()
    {
        Assert.That(Schemas(Decide(Of([QueuedDisk("o-1", 900 * Gb)], [Node()]))), Is.EqualTo(new[] { "place-job" }));
        Assert.That(Schemas(Decide(Of([Queued()], [Node() with { FreeDiskBytes = 1 }]))), Is.EqualTo(new[] { "place-job" }));
    }

    [Test]
    public void A_placed_order_not_started_past_the_fetch_bound_is_failed_once_and_a_started_one_is_not()
    {
        var late = Placed(started: null) with { PlacedAt = Now.AddSeconds(-3601) };
        var failed = Decide(Of([late], [Node()])).Single();
        Assert.That((failed.Schema, failed.Data["Why"]!.GetValue<string>()), Is.EqualTo(("fail-job", "inputs-not-fetched")));
        Assert.That(failed.Id, Is.EqualTo(Decide(Of([late], [Node()])).Single().Id));
        Assert.That(Decide(Of([late with { PlacedAt = Now.AddSeconds(-3600) }], [Node()])), Is.Empty, "at the bound, not past it");
        Assert.That(Decide(Of([late with { StartedAt = Now.AddMinutes(-5) }], [Node()])), Is.Empty);
        Assert.That(Decide(Of([late with { PlacedAt = Now.AddSeconds(-3601) }], [Node()]) with { InputSeconds = 7200 }), Is.Empty, "the platform setting's bound");
    }

    [Test]
    public void An_output_pending_past_its_bound_is_failed_with_the_reason_once()
    {
        var pending = new BoardOutput("o-0", "buyer", Now.AddSeconds(-7201), "n-1", 100 * Gb);
        var failed = Decide(Of() with { Outputs = [pending] }).Single();
        Assert.That((failed.Schema, failed.Type, failed.TenantId), Is.EqualTo(("fail-job-output", "FailJobOutput", "buyer")));
        Assert.That(failed.Data.ToJsonString(), Is.EqualTo("""{"Order":"o-0","TenantId":"buyer","Reason":"its output was not uploaded within storage.output_seconds"}"""));
        Assert.That(Decide(Of() with { Outputs = [pending with { EndedAt = Now.AddSeconds(-7200) }] }), Is.Empty);
        Assert.That(Decide(Of() with { Outputs = [pending], OutputSeconds = 14400 }), Is.Empty);
    }
}
