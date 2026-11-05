using System.Text;
using System.Text.Json.Nodes;
using Windlet.ProcessManagers.MarketPm;
using static Tests.Boards;

namespace Tests;

/// <summary>
/// Placement on the card's model (behavioralstate/spec#253): an order by an offer or a filter goes only to a card whose reported name one
/// of its accepted offers names, the cheapest such offer first, then the best fit within it, and is placed as that offer; a card no
/// accepted offer names takes none of it, and an order by size places as it always did.
/// </summary>
public class OfferPlacementTests
{
    private const string Rtx3090 = "NVIDIA GeForce RTX 3090";
    private const string Rtx4090 = "NVIDIA GeForce RTX 4090";
    private static readonly BoardOffer Offer3090 = new("rtx-3090", 0.00008m, [Rtx3090]);
    private static readonly BoardOffer Offer4090 = new("rtx-4090", 0.00011m, [Rtx4090]);

    private static BoardNode Rig(string id, params JsonObject[] devices) => Node(id, devices: devices);

    private static BoardOrder ByOffer(params BoardOffer[] accepted) => Queued(memory: 24 * Gb) with { Accepted = accepted };

    private static (string Node, string Device, string? Offer) Where(MarketCommand place) =>
        (place.Data["NodeId"]!.GetValue<string>(), place.Data["Device"]!.GetValue<string>(), place.Data["Offer"]?.GetValue<string>());

    [Test]
    public void A_filter_order_with_a_3090_and_a_4090_free_goes_to_the_cheaper_whatever_their_order_on_the_board()
    {
        var nodes = new[] { Rig("n-4090", Device(name: Rtx4090)), Rig("n-3090", Device(name: Rtx3090)) };

        var place = Decide(Of([ByOffer(Offer4090, Offer3090)], nodes)).Single();

        Assert.That((place.Schema, Where(place)), Is.EqualTo(("place-job", ("n-3090", "gpu-0", (string?)"rtx-3090"))));
    }

    [Test]
    public void An_order_for_the_4090_waits_for_it_while_only_the_3090_is_free()
    {
        var nodes = new[] { Rig("n-4090", Device(name: Rtx4090, busy: true)), Rig("n-3090", Device(name: Rtx3090)) };

        Assert.That(Decide(Of([ByOffer(Offer4090)], nodes)), Is.Empty);
        Assert.That(Where(Decide(Of([ByOffer(Offer4090)], [nodes[0] with { Devices = new JsonArray(Device(name: Rtx4090)) }, nodes[1]])).Single()), Is.EqualTo(("n-4090", "gpu-0", (string?)"rtx-4090")));
    }

    [Test]
    public void A_card_whose_name_no_accepted_offer_names_takes_no_order_by_an_offer_or_a_filter_but_still_takes_one_by_size()
    {
        var unnamed = Rig("n-1", Device(memory: 48 * Gb, name: "NVIDIA RTX A6000"));

        Assert.That(Decide(Of([ByOffer(Offer3090, Offer4090)], [unnamed])), Is.Empty);
        var bySize = Decide(Of([Queued(memory: 24 * Gb)], [unnamed])).Single();
        Assert.That(Where(bySize), Is.EqualTo(("n-1", "gpu-0", (string?)null)), "an order by size names no offer");
        Assert.That(bySize.Data.ContainsKey("Offer"), Is.False);
    }

    [Test]
    public void Within_the_cheapest_offer_the_smallest_card_that_holds_it_wins_and_a_name_matches_whatever_its_case_and_spaces()
    {
        var nodes = new[] { Rig("n-big", Device(memory: 48 * Gb, name: Rtx3090)), Rig("n-small", Device(memory: 24 * Gb, name: "  nvidia geforce rtx 3090 ")), Rig("n-4090", Device(name: Rtx4090)) };

        Assert.That(Where(Decide(Of([ByOffer(Offer4090, Offer3090)], nodes)).Single()), Is.EqualTo(("n-small", "gpu-0", (string?)"rtx-3090")));
    }

    [Test]
    public void A_card_of_an_accepted_model_still_needs_the_orders_floors()
    {
        var small = Rig("n-1", Device(memory: 16 * Gb, name: Rtx4090));

        Assert.That(Decide(Of([ByOffer(Offer4090)], [small])), Is.Empty, "named, but short of the order's memory");
    }

    [Test]
    public void A_requeued_filter_order_is_placed_again_by_the_same_rule_on_another_model_as_that_model()
    {
        var requeued = ByOffer(Offer3090, Offer4090) with { Attempt = 2, RequeuedAt = Now.AddSeconds(-5), TriedNodes = new HashSet<string> { "n-3090" } };
        var nodes = new[] { Rig("n-3090", Device(name: Rtx3090)), Rig("n-4090", Device(name: Rtx4090)) };

        Assert.That(Where(Decide(Of([requeued], nodes)).Single()), Is.EqualTo(("n-4090", "gpu-0", (string?)"rtx-4090")), "the 3090's node failed it; the 4090 sets its own price");
    }

    [Test]
    public void The_accepted_offers_are_read_from_get_market_board_and_from_JobQueuedV9_alike()
    {
        var board = Board.Parse(new JsonObject
        {
            ["orders"] = new JsonArray(new JsonObject
            {
                ["order"] = "o-1", ["tenant_id"] = "buyer", ["queued_at"] = "2026-10-24T07:59:50Z", ["memory_bytes"] = 24 * Gb, ["compute_api"] = "cuda",
                ["accepted"] = new JsonArray(new JsonObject { ["offer"] = "rtx-3090", ["price_per_second"] = 0.00008, ["device_names"] = new JsonArray(Rtx3090) })
            }),
            ["nodes"] = new JsonArray(),
            ["telemetry"] = new JsonObject { ["pulse_at"] = "2026-10-24T07:59:58Z", ["caught_up"] = true }
        }.ToJsonString(), out var why)!;
        var queued = (MarketEvents.Read("JobQueuedV9", "WindletMarket-Ordering-o-2", Encoding.UTF8.GetBytes(new JsonObject
        {
            ["TenantId"] = "buyer", ["Asked"] = "rtx-3090", ["QueuedAt"] = "2026-10-24T07:59:50Z", ["MemoryBytes"] = 24 * Gb, ["ComputeApi"] = "cuda",
            ["Accepted"] = new JsonArray(new JsonObject { ["Offer"] = "rtx-3090", ["PricePerSecond"] = 0.00008, ["Model"] = "RTX 3090", ["DeviceNames"] = new JsonArray(Rtx3090) })
        }.ToJsonString()), Encoding.UTF8.GetBytes("""{"$correlationId":"o-2"}""")) as MarketChange.OrderQueued)!.Order;

        Assert.That(why, Is.Null);
        foreach (var accepted in new[] { board.Orders.Single().Accepted, queued.Accepted })
            Assert.That(accepted!.Select(a => (a.Offer, a.PricePerSecond, string.Join("|", a.DeviceNames))), Is.EqualTo(new[] { ("rtx-3090", 0.00008m, Rtx3090) }));
    }

    [Test]
    public void A_card_sells_as_its_offer_whatever_the_smallest_size_its_node_sells()
    {
        var rig = Rig("n-3090", Device(name: Rtx3090)) with { SmallestMemoryBytes = 48 * Gb };

        Assert.That(Where(Decide(Of([ByOffer(Offer3090)], [rig])).Single()), Is.EqualTo(("n-3090", "gpu-0", (string?)"rtx-3090")));
        Assert.That(Decide(Of([Queued(memory: 24 * Gb)], [rig])), Is.Empty, "an order by size below the node's smallest still waits");
    }
}
