using System.Text;
using System.Text.Json.Nodes;
using Windlet.ProcessManagers.MarketPm;
using static Tests.Boards;

namespace Tests;

/// <summary>
/// Placement on the account's own card (Windlet.Ui#171, the private fleet; Windlet.Ui#234): an order goes only to a card of its own
/// account whose reported name it accepts, the best fit first, and is placed as what it accepted; another account's card of the same name
/// never takes it, and an order that accepts none, by size from before Windlet.Ui#234, takes no device.
/// </summary>
public class OfferPlacementTests
{
    private const string Rtx4090 = "NVIDIA GeForce RTX 4090";
    private static readonly BoardOffer Own4090 = new(BoardOffer.Own, [Rtx4090]);

    private static BoardNode Rig(string id, params JsonObject[] devices) => Node(id, devices: devices);

    private static BoardOrder ByCard(params BoardOffer[] accepted) => Queued(memory: 24 * Gb) with { Accepted = accepted };

    private static (string Node, string Device, string? Offer) Where(MarketCommand place) =>
        (place.Data["NodeId"]!.GetValue<string>(), place.Data["Device"]!.GetValue<string>(), place.Data["Offer"]?.GetValue<string>());

    [Test]
    public void An_order_goes_only_to_a_card_of_its_own_account_of_the_name_it_accepts()
    {
        var order = ByCard(Own4090);
        var strangers = Rig("n-1", Device(name: Rtx4090)) with { TenantId = "stranger" };
        var ownOther = Rig("n-2", Device(memory: 48 * Gb, name: "NVIDIA L40S"));

        Assert.That(Decide(Of([order], [strangers, ownOther])), Is.Empty, "another account's 4090 never takes it, and its own L40S is not the card it named");
        var place = Decide(Of([order], [strangers, ownOther, Rig("n-3", Device(name: Rtx4090))])).Single();
        Assert.That((place.Schema, Where(place), place.Data["NodeTenantId"]!.GetValue<string>()), Is.EqualTo(("place-job", ("n-3", "gpu-0", (string?)BoardOffer.Own), order.TenantId)));
    }

    [Test]
    public void An_order_held_to_the_node_its_store_is_on_goes_to_that_node_alone_however_good_a_fit_another_is()
    {
        var held = ByCard(Own4090) with { HeldTo = "lab-n-2" };
        var better = Rig("n-1", Device(memory: 24 * Gb, name: Rtx4090));
        var bigger = Rig("n-2", Device(memory: 48 * Gb, name: Rtx4090));

        Assert.That(Where(Decide(Of([held], [better, bigger])).Single()), Is.EqualTo(("n-2", "gpu-0", (string?)BoardOffer.Own)), "the smaller card is another node's");
        Assert.That(Decide(Of([held], [better])), Is.Empty, "its node is not up, so it waits");
        var strangersOfThatName = Rig("n-2", Device(name: Rtx4090)) with { TenantId = "stranger" };
        Assert.That(Decide(Of([held], [strangersOfThatName])), Is.Empty, "a node of that name on another account is not its");
    }

    [Test]
    public void The_smallest_card_that_holds_it_wins_and_a_name_matches_whatever_its_case_and_spaces()
    {
        var nodes = new[] { Rig("n-big", Device(memory: 48 * Gb, name: Rtx4090)), Rig("n-small", Device(memory: 24 * Gb, name: "  nvidia geforce rtx 4090 ")) };

        Assert.That(Where(Decide(Of([ByCard(Own4090)], nodes)).Single()), Is.EqualTo(("n-small", "gpu-0", (string?)BoardOffer.Own)));
    }

    [Test]
    public void A_card_of_the_accepted_name_still_needs_the_orders_floors()
    {
        var small = Rig("n-1", Device(memory: 16 * Gb, name: Rtx4090));

        Assert.That(Decide(Of([ByCard(Own4090)], [small])), Is.Empty, "named, but short of the order's memory");
    }

    [Test]
    public void An_order_that_accepts_no_card_takes_no_device_and_fails_once_its_wait_is_over()
    {
        var bySize = Queued(memory: 24 * Gb, queued: Now.AddSeconds(-10)) with { Accepted = null };
        var free = Rig("n-1", Device(name: Rtx4090));

        Assert.That(Decide(Of([bySize], [free])), Is.Empty, "an order by size, taken before Windlet.Ui#234, is placed nowhere");
        var failed = Decide(Of([bySize with { QueuedAt = Now.AddSeconds(-600) }], [free]) with { QueueWaitSeconds = 600 }).Single();
        Assert.That((failed.Schema, failed.Data["Why"]!.GetValue<string>()), Is.EqualTo(("fail-job", MarketDecisions.NoNodeInTime)));
    }

    [Test]
    public void A_requeued_order_is_placed_again_by_the_same_rule_on_another_of_its_own_nodes()
    {
        var requeued = ByCard(Own4090) with { Attempt = 2, RequeuedAt = Now.AddSeconds(-5), TriedNodes = new HashSet<string> { "n-1" } };
        var nodes = new[] { Rig("n-1", Device(name: Rtx4090)), Rig("n-2", Device(name: Rtx4090)) };

        Assert.That(Where(Decide(Of([requeued], nodes)).Single()), Is.EqualTo(("n-2", "gpu-0", (string?)BoardOffer.Own)), "n-1 failed it");
    }

    [Test]
    public void The_accepted_cards_are_read_from_get_market_board_and_from_JobQueuedV9_alike_whatever_price_they_name()
    {
        var board = Board.Parse(new JsonObject
        {
            ["orders"] = new JsonArray(new JsonObject
            {
                ["order"] = "o-1", ["tenant_id"] = "operator", ["queued_at"] = "2026-10-24T07:59:50Z", ["memory_bytes"] = 24 * Gb, ["compute_api"] = "cuda",
                ["accepted"] = new JsonArray(new JsonObject { ["offer"] = "own", ["price_per_second"] = 0, ["device_names"] = new JsonArray(Rtx4090) })
            }),
            ["nodes"] = new JsonArray(),
            ["telemetry"] = new JsonObject { ["pulse_at"] = "2026-10-24T07:59:58Z", ["caught_up"] = true }
        }.ToJsonString(), out var why)!;
        var queued = (MarketEvents.Read("JobQueuedV9", "WindletMarket-Ordering-o-2", Encoding.UTF8.GetBytes(new JsonObject
        {
            ["TenantId"] = "operator", ["Asked"] = "own", ["QueuedAt"] = "2026-10-24T07:59:50Z", ["MemoryBytes"] = 24 * Gb, ["ComputeApi"] = "cuda",
            ["Accepted"] = new JsonArray(new JsonObject { ["Offer"] = "own", ["PricePerSecond"] = 0, ["Model"] = Rtx4090, ["DeviceNames"] = new JsonArray(Rtx4090) })
        }.ToJsonString()), Encoding.UTF8.GetBytes("""{"$correlationId":"o-2"}""")) as MarketChange.OrderQueued)!.Order;

        Assert.That(why, Is.Null);
        foreach (var accepted in new[] { board.Orders.Single().Accepted, queued.Accepted })
            Assert.That(accepted!.Select(a => (a.Offer, string.Join("|", a.DeviceNames))), Is.EqualTo(new[] { ("own", Rtx4090) }));
    }
}
