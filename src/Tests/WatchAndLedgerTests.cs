using System.Text.Json.Nodes;
using Windlet.ProcessManagers.MarketPm;
using static Tests.Boards;

namespace Tests;

/// <summary>Since when the readings are trusted, and what market-pm holds of what it sent until its state shows it.</summary>
public class WatchAndLedgerTests
{
    [Test]
    public void The_telemetry_is_current_from_the_first_fresh_caught_up_pulse_until_one_is_stale_or_behind()
    {
        var watch = new TelemetryWatch(TimeSpan.FromSeconds(30));
        Assert.That(watch.Observe(new TelemetryPulse(null, false), Now), Is.Null, "no pulse yet");
        Assert.That(watch.Observe(new TelemetryPulse(Now.AddSeconds(-5), true), Now), Is.EqualTo(Now));
        Assert.That(watch.Observe(new TelemetryPulse(Now.AddSeconds(5), true), Now.AddSeconds(10)), Is.EqualTo(Now), "unbroken");
        Assert.That(watch.Observe(new TelemetryPulse(Now.AddSeconds(15), false), Now.AddSeconds(20)), Is.Null, "behind");
        Assert.That(watch.Observe(new TelemetryPulse(Now.AddSeconds(25), true), Now.AddSeconds(30)), Is.EqualTo(Now.AddSeconds(30)), "counted again from here");
        Assert.That(watch.Observe(new TelemetryPulse(Now.AddSeconds(25), true), Now.AddSeconds(56)), Is.Null, "stale");
        Assert.That(watch.Observe(new TelemetryPulse(Now.AddSeconds(60), true), Now.AddSeconds(60)), Is.EqualTo(Now.AddSeconds(60)));
        watch.Break();
        Assert.That(watch.Observe(new TelemetryPulse(Now.AddSeconds(70), true), Now.AddSeconds(70)), Is.EqualTo(Now.AddSeconds(70)), "a board not read breaks it");
    }

    [Test]
    public void A_command_sent_is_not_sent_again_within_the_window()
    {
        var ledger = new DispatchLedger(TimeSpan.FromSeconds(30));
        var fail = Decide(Of([Queued(queued: Now.AddHours(-1))])).Single();
        ledger.Sent(fail, Now);
        ledger.Align(Of([Queued(queued: Now.AddHours(-1))]), Now.AddSeconds(29));
        Assert.That(ledger.SentRecently(fail), Is.True);
        ledger.Align(Of([Queued(queued: Now.AddHours(-1))]), Now.AddSeconds(30));
        Assert.That(ledger.SentRecently(fail), Is.False, "the window passed: sent again if still due");
    }

    [Test]
    public void A_command_the_api_did_not_take_is_held_for_the_retry_window_and_the_first_lapse_is_when_to_decide_again()
    {
        var ledger = new DispatchLedger(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(5));
        Assert.That(ledger.NextExpiry(), Is.Null);
        var place = Decide(Of([Queued()], [Node()])).Single();
        var fail = Decide(Of([Queued("o-2", queued: Now.AddHours(-1))])).Single();
        ledger.Sent(place, Now);
        ledger.Failed(fail, Now.AddSeconds(1));
        Assert.That(ledger.NextExpiry(), Is.EqualTo(Now.AddSeconds(6)), "the failed one's retry");

        ledger.Align(Of([Queued(), Queued("o-2", queued: Now.AddHours(-1))]), Now.AddSeconds(6));
        Assert.That(ledger.SentRecently(fail), Is.False, "tried again");
        Assert.That(ledger.SentRecently(place), Is.True);
        Assert.That(ledger.NextExpiry(), Is.EqualTo(Now.AddSeconds(30)), "the placement's window");
    }

    [Test]
    public void A_placement_holds_its_device_until_the_board_shows_the_order_placed_or_gone_or_the_window_passes()
    {
        var ledger = new DispatchLedger(TimeSpan.FromSeconds(30));
        var place = Decide(Of([Queued()], [Node()])).Single();
        ledger.Sent(place, Now);
        Assert.That(ledger.InFlight.Single(), Is.EqualTo(new Placement("o-1", "n-1", "gpu-0", Now)));

        ledger.Align(Of([Queued()]), Now.AddSeconds(2));
        Assert.That(ledger.InFlight, Has.Count.EqualTo(1), "the board does not show it yet");
        ledger.Align(Of([Placed()]), Now.AddSeconds(4));
        Assert.That(ledger.InFlight, Is.Empty, "placed");

        ledger.Sent(place, Now);
        ledger.Align(Of(), Now.AddSeconds(2));
        Assert.That(ledger.InFlight, Is.Empty, "ended");

        ledger.Sent(place, Now);
        ledger.Align(Of([Queued()]), Now.AddSeconds(30));
        Assert.That(ledger.InFlight, Is.Empty, "never shown: placed again");
    }

    [Test]
    public void A_placement_being_sent_holds_its_device_and_is_not_sent_again_until_answered_and_a_refused_one_frees_it()
    {
        var ledger = new DispatchLedger(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(5));
        var place = Decide(Of([Queued()], [Node()])).Single();
        ledger.Sending(place, Now);
        ledger.Align(Of([Queued()]), Now.AddMinutes(5));
        Assert.That((ledger.SentRecently(place), ledger.InFlight.Count, ledger.NextExpiry()), Is.EqualTo((true, 1, (DateTime?)null)), "unanswered: held, and no lapse to wake for");

        ledger.Failed(place, Now.AddMinutes(5));
        Assert.That((ledger.InFlight.Count, ledger.NextExpiry()), Is.EqualTo((0, (DateTime?)Now.AddMinutes(5).AddSeconds(5))), "refused: the device is free, the order tried again after the retry");
        ledger.Failed(place, Now.AddMinutes(6));
        Assert.That(ledger.NextExpiry(), Is.EqualTo(Now.AddMinutes(6).AddSeconds(10)), "refused again: twice the wait");
        ledger.Sent(place, Now.AddMinutes(7));
        ledger.Failed(place, Now.AddMinutes(8));
        Assert.That(ledger.NextExpiry(), Is.EqualTo(Now.AddMinutes(8).AddSeconds(5)), "taken in between: the wait starts over");
    }

    [Test]
    public void An_earlier_attempts_placement_answered_after_the_requeue_holds_neither_the_order_nor_the_device()
    {
        var ledger = new DispatchLedger(TimeSpan.FromSeconds(30));
        var place = Decide(Of([Queued()], [Node()])).Single();
        ledger.Sending(place, Now);
        ledger.Sent(place, Now.AddSeconds(2));
        ledger.Align(Of([Queued() with { Attempt = 2, RequeuedAt = Now.AddSeconds(1), TriedNodes = new HashSet<string> { "n-1" } }]), Now.AddSeconds(3));
        Assert.That(ledger.InFlight, Is.Empty, "the order is placed on another node at once");
    }

    [Test]
    public void A_command_refused_again_and_again_waits_at_most_an_hour()
    {
        var ledger = new DispatchLedger(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(5));
        var fail = Decide(Of([Queued(queued: Now.AddHours(-1))])).Single();
        for (var i = 0; i < 20; i++) ledger.Failed(fail, Now);
        Assert.That(ledger.NextExpiry(), Is.EqualTo(Now + DispatchLedger.LongestRetry));
    }

    [Test]
    public void The_board_reads_the_shape_get_market_board_serves_and_half_a_board_is_none()
    {
        var json = new JsonObject
        {
            ["orders"] = new JsonArray(new JsonObject
            {
                ["order"] = "o-1", ["tenant_id"] = "buyer", ["queued_at"] = "2026-10-24T07:59:50Z", ["deadline_seconds"] = null, ["memory_bytes"] = 8 * Gb,
                ["compute_api"] = "cuda", ["compute_version"] = "12.0", ["node_id"] = null, ["device"] = null, ["started_at"] = null, ["stopping_since"] = null,
                ["host_memory_bytes"] = 16 * Gb
            }),
            ["nodes"] = new JsonArray(new JsonObject
            {
                ["node_id"] = "n-1", ["tenant_id"] = "operator", ["name"] = "lab-a", ["state"] = "up", ["holds_key"] = true,
                ["heard_at"] = "2026-10-24T07:59:55.1234567", ["driver"] = "580.95", ["devices"] = new JsonArray(Device()), ["host_memory_bytes"] = 32 * Gb,
                ["smallest_memory_bytes"] = 24 * Gb
            }),
            ["telemetry"] = new JsonObject { ["pulse_at"] = "2026-10-24T07:59:58Z", ["caught_up"] = true }
        };
        var board = Board.Parse(json.ToJsonString(), out var why)!;
        Assert.That(why, Is.Null);
        var requeued = (JsonObject)json["orders"]![0]!.DeepClone();
        requeued["attempt"] = 2;
        requeued["requeued_at"] = "2026-10-24T07:59:55Z";
        requeued["tried_nodes"] = new JsonArray("n-9");
        var again = Board.Parse(new JsonObject { ["orders"] = new JsonArray(requeued), ["nodes"] = new JsonArray(), ["telemetry"] = json["telemetry"]!.DeepClone() }.ToJsonString(), out _)!.Orders.Single();
        Assert.That((again.Attempt, again.WaitingSince, again.Tried("n-9"), again.Tried("n-1")), Is.EqualTo((2, Now.AddSeconds(-5), true, false)));
        Assert.Multiple(() =>
        {
            Assert.That(board.Orders.Single(), Is.EqualTo(new BoardOrder("o-1", "buyer", Now.AddSeconds(-10), null, 8 * Gb, "cuda", "12.0", null, null, null, null, 16 * Gb)));
            var node = board.Nodes.Single();
            Assert.That((node.NodeId, node.TenantId, node.Name, node.IsUp, node.HoldsKey, node.HostMemoryBytes), Is.EqualTo(("n-1", "operator", "lab-a", true, true, (long?)(32 * Gb))));
            Assert.That(node.SmallestMemoryBytes, Is.EqualTo(24 * Gb), "the floor of the smallest size it sells");
            Assert.That(node.HeardAt, Is.EqualTo(Now.AddSeconds(-5).AddTicks(1234567)), "a time with no zone is the platform's, UTC");
            Assert.That(node.HeardAt!.Value.Kind, Is.EqualTo(DateTimeKind.Utc));
            Assert.That(Fit.Id((JsonObject)node.Devices.Single()!), Is.EqualTo("gpu-0"));
            Assert.That(board.Telemetry, Is.EqualTo(new TelemetryPulse(Now.AddSeconds(-2), true)));
        });

        json.Remove("telemetry");
        Assert.That(Board.Parse(json.ToJsonString(), out why), Is.Null);
        Assert.That(why, Does.Contain("telemetry"));
        Assert.That(Board.Parse("""{"orders":[{"order":"o-1"}],"nodes":[],"telemetry":{}}""", out why), Is.Null, "an order without its account");
        Assert.That(Board.Parse("not json", out _), Is.Null);
    }
}
