using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Windlet.ProcessManagers.MarketPm;
using static Tests.Boards;
using static Tests.MarketEventsTests;

namespace Tests;

/// <summary>
/// The whole loop on a fake clock, its subscriptions raised by the test: the board is read when the store subscription is
/// confirmed and once more a little later, in place of the first, and never again until it is confirmed again; from then on
/// the market's events and the nodes' readings are what it decides on, and the clock alone only where a bound passes. A
/// node's silence counts only while the edge's pulse is fresh, market-pm's readings queue live and its state aligned.
/// </summary>
public class MarketPmServiceTests
{
    private static readonly TimeSpan Step = TimeSpan.FromSeconds(1);

    private FakeTimeProvider _clock = null!;
    private FakeWire _wire = null!;
    private MarketPmSettings _settings = null!;
    private FakeEvents _events = null!;
    private FakeReadings _readings = null!;
    private Logs<MarketPmService> _logs = null!;

    [SetUp]
    public void SetUp()
    {
        _clock = new FakeTimeProvider(Now);
        _wire = new FakeWire { Board = BoardJson() };
        _settings = new MarketPmSettings { BaasApiUrl = "https://api.windlet.test/", BaasApiKey = "pm-key", DispatchEnabled = true, AlignSettleSeconds = 0 };
        _events = new FakeEvents();
        _readings = new FakeReadings();
        _logs = new Logs<MarketPmService>();
    }

    [TearDown]
    public void TearDown() => _wire.Dispose();

    [Test]
    public async Task On_the_confirmed_subscription_it_reads_the_board_once_and_places_what_is_queued_once()
    {
        using var service = await StartAsync();
        _events.Raise(new MarketSignal.Live());
        Assert.That(await Eventually(() => _wire.Commands.Count == 1), Is.True);
        Assert.That(_wire.Commands.Single().Schema, Is.EqualTo("place-job"));

        _readings.Raise(new ReadingSignal.Live());
        _readings.Raise(new ReadingSignal.Reading("n-1", new JsonArray(Device()), Now));
        await Task.Delay(200);
        Assert.That((_wire.Reads, _wire.Commands.Count), Is.EqualTo((1, 1)), "a reading decides again, and the placement is held until its event");
        await service.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task Dark_it_logs_what_it_would_send_and_sends_nothing()
    {
        _settings.DispatchEnabled = false;
        using var service = await StartAsync();
        _events.Raise(new MarketSignal.Live());
        Assert.That(await Eventually(() => _logs.Lines.Any(l => l.StartsWith("market-pm (dark) would send place-job"))), Is.True);
        Assert.That(_wire.Commands, Is.Empty);
        Assert.That(_logs.Lines.First(), Does.Contain("dispatch off (dark)"));
        await service.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task An_order_queued_after_the_alignment_is_placed_on_its_event_with_no_read_of_the_board()
    {
        _wire.Board = BoardJson(order: false);
        using var service = await StartAsync();
        _events.Raise(new MarketSignal.Live());
        Assert.That(await Eventually(() => _logs.Lines.Any(l => l.StartsWith("market-pm: aligned"))), Is.True);

        _events.Raise(Queuing());
        Assert.That(await Eventually(() => _wire.Commands.Count == 1), Is.True);
        Assert.That((_wire.Commands.Single().Schema, _wire.Reads), Is.EqualTo(("place-job", 1)));
        await service.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task What_happens_between_the_confirmation_and_the_read_is_folded_onto_the_board()
    {
        _settings.AlignSettleSeconds = 2;
        _wire.Board = BoardJson(order: false);
        using var service = await StartAsync();
        _events.Raise(new MarketSignal.Live());
        _events.Raise(Queuing());
        Assert.That(await Run(TimeSpan.FromSeconds(10), () => _wire.Commands.Count == 1), Is.True);
        Assert.That(_wire.Commands.Single().Time, Is.GreaterThanOrEqualTo(Now.AddSeconds(2)), "decided once aligned, not before");
        Assert.That(_wire.Reads, Is.EqualTo(1));
        await service.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task The_second_read_adds_what_the_first_was_too_early_to_show_and_then_the_board_is_not_read_again()
    {
        _wire.NextBoards.Enqueue(BoardJson(order: false));
        using var service = await StartAsync();
        _events.Raise(new MarketSignal.Live());
        Assert.That(await Run(TimeSpan.FromSeconds(30), () => _wire.Commands.Count == 1), Is.True);
        Assert.That(_wire.Commands.Single().Time, Is.GreaterThanOrEqualTo(Now.AddSeconds(15)));

        await Run(TimeSpan.FromMinutes(2), () => false);
        Assert.That(_wire.Reads, Is.EqualTo(2), "no polling");
        Assert.That(service.Aligns, Is.EqualTo(2));
        await service.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task An_order_the_first_read_showed_and_the_second_does_not_is_no_longer_supervised()
    {
        // The read model behind on the first read: o-1 had ended while market-pm was not subscribed. No node could take it then.
        _wire.NextBoards.Enqueue(BoardJson(node: false));
        _wire.Board = BoardJson(order: false);
        using var service = await StartAsync();
        _events.Raise(new MarketSignal.Live());
        await Run(TimeSpan.FromSeconds(40), () => false);
        Assert.That(_wire.Reads, Is.EqualTo(2));
        Assert.That(_wire.Commands, Is.Empty, "o-1 is not placed on the node the second read shows");
        await service.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task What_arrived_since_the_confirmation_is_folded_onto_the_second_read_too()
    {
        _wire.Board = BoardJson(order: false, node: false);
        using var service = await StartAsync();
        _events.Raise(new MarketSignal.Live());
        Assert.That(await Eventually(() => _wire.Reads == 1), Is.True);
        _events.Raise(Event("NodeRegisteredV1", "WindletMarket-Hosting-n-1", new JsonObject { ["TenantId"] = "operator", ["Name"] = "lab-a" }, Meta("n-1", "operator")));
        _events.Raise(Event("NodeStateChangedV1", "WindletMarket-Hosting-n-1", new JsonObject { ["State"] = "up" }, Meta("n-1")));
        _readings.Raise(new ReadingSignal.Live());
        _readings.Raise(new ReadingSignal.Reading("n-1", new JsonArray(Device()), Now));
        Assert.That(await Run(TimeSpan.FromSeconds(30), () => _wire.Reads == 2), Is.True);
        // The second read does not show the node yet; it is still supervised, and takes the order queued next.
        _events.Raise(Queuing());
        Assert.That(await Eventually(() => _wire.Commands.Count == 1), Is.True);
        Assert.That(_wire.Commands.Single().Schema, Is.EqualTo("place-job"));
        await service.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task A_send_the_api_did_not_take_is_tried_again_once_the_retry_window_passes()
    {
        _wire.CommandStatus = System.Net.HttpStatusCode.ServiceUnavailable;
        using var service = await StartAsync();
        _events.Raise(new MarketSignal.Live());
        Assert.That(await Eventually(() => service.FailedSends == 1), Is.True);

        _wire.CommandStatus = System.Net.HttpStatusCode.Created;
        Assert.That(await Run(TimeSpan.FromSeconds(10), () => _wire.Commands.Count == 2), Is.True);
        Assert.That(_wire.Commands[1].Time, Is.GreaterThanOrEqualTo(Now.AddSeconds(5)));
        await Run(TimeSpan.FromSeconds(20), () => false);
        Assert.That(_wire.Commands, Has.Count.EqualTo(2), "taken: held while its event has not arrived");
        await service.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task An_output_whose_failure_is_never_answered_does_not_delay_marking_a_node_up()
    {
        _wire.Hangs = "fail-job-output";
        var board = JsonNode.Parse(BoardJson(order: false, heard: "2026-10-24T07:00:00Z"))!.AsObject();
        board["nodes"]![0]!["state"] = "lost";
        board["outputs"] = new JsonArray(new JsonObject { ["order"] = "o-0", ["tenant_id"] = "buyer", ["ended_at"] = "2026-10-24T05:00:00Z", ["node_id"] = "n-1" });
        _wire.Board = board.ToJsonString();
        using var service = await StartAsync();
        _events.Raise(new MarketSignal.Live());
        Assert.That(await Eventually(() => _wire.Commands.Any(c => c.Schema == "fail-job-output")), Is.True);

        _readings.Raise(new ReadingSignal.Live());
        _readings.Raise(new ReadingSignal.Reading("n-1", new JsonArray(Device()), Now));
        Assert.That(await Eventually(() => _wire.Commands.Any(c => c.Schema == "mark-node-up")), Is.True, "the node heard again is marked up while the output's failure waits");
        await Run(TimeSpan.FromSeconds(30), () => false);
        Assert.That(_wire.Commands.Count(c => c.Schema == "fail-job-output"), Is.EqualTo(1), "not sent again while it is not answered");
        await service.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task A_node_of_another_account_with_the_same_name_does_not_wait_on_one_whose_send_is_never_answered()
    {
        _wire.Hangs = "mark-node-lost";
        var board = JsonNode.Parse(BoardJson(order: false))!.AsObject();
        var mine = board["nodes"]![0]!.AsObject();
        mine["state"] = "lost";
        var theirs = (JsonObject)mine.DeepClone();
        (theirs["node_id"], theirs["tenant_id"], theirs["state"], theirs["holds_key"]) = ("n-2", "another", "up", false);
        board["nodes"] = new JsonArray(theirs, mine.DeepClone());
        _wire.Board = board.ToJsonString();
        using var service = await StartAsync();
        _events.Raise(new MarketSignal.Live());
        Assert.That(await Eventually(() => _wire.Commands.Any(c => c.Schema == "mark-node-up")), Is.True, "lab-a of operator is marked up while lab-a of another waits");
        Assert.That(_wire.Commands.Select(c => c.Schema), Does.Contain("mark-node-lost"));
        await service.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task A_send_the_api_keeps_refusing_is_asked_less_and_less_often()
    {
        _wire.CommandStatus = System.Net.HttpStatusCode.ServiceUnavailable;
        using var service = await StartAsync();
        _events.Raise(new MarketSignal.Live());
        await Run(TimeSpan.FromSeconds(80), () => false);
        var times = _wire.Commands.Select(c => (c.Time - Now).TotalSeconds).ToList();
        Assert.That(times, Is.EqualTo(new[] { 0d, 5, 15, 35, 75 }).Within(1.5), "after 5 s, then 10, 20 and 40");
        await service.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task A_silent_node_is_lost_once_the_readings_have_been_trusted_for_the_whole_bound()
    {
        _wire.Board = BoardJson(order: false);
        using var service = await StartAsync();
        _events.Raise(new MarketSignal.Live());
        _readings.Raise(new ReadingSignal.Live());
        Assert.That(await Run(TimeSpan.FromSeconds(120), Lost, PulseEvery10s), Is.True);
        Assert.That(LostAt(), Is.InRange(Now.AddSeconds(90), Now.AddSeconds(100)));
        await service.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task A_pulse_that_stops_breaks_the_trust_when_it_goes_stale_so_no_node_is_lost_for_the_edges_outage()
    {
        _wire.Board = BoardJson(order: false);
        using var service = await StartAsync();
        _events.Raise(new MarketSignal.Live());
        _readings.Raise(new ReadingSignal.Live());
        // Pulses until 08:00:20, none until 08:01:40; the node last heard at 08:00:40, within the pulse's freshness.
        Assert.That(await Run(TimeSpan.FromSeconds(260), Lost, t =>
        {
            if (t == TimeSpan.FromSeconds(40)) _readings.Raise(new ReadingSignal.Reading("n-1", new JsonArray(Device()), Now + t));
            if (t <= TimeSpan.FromSeconds(20) || t >= TimeSpan.FromSeconds(100)) PulseEvery10s(t);
        }), Is.True);
        Assert.That(LostAt(), Is.InRange(Now.AddSeconds(190), Now.AddSeconds(200)), "trusted again from 08:01:40, not lost at 08:02:10");
        await service.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task A_pulse_that_goes_stale_while_the_store_is_dropped_breaks_the_trust_so_no_node_is_lost_for_the_outage()
    {
        _wire.Board = BoardJson(order: false);
        using var service = await StartAsync();
        _events.Raise(new MarketSignal.Live());
        _readings.Raise(new ReadingSignal.Live());
        // Trusted from 08:00:00; the store drops at 08:00:30 and the edge stops pulsing after 08:00:30; both back at 08:02:30.
        Assert.That(await Run(TimeSpan.FromSeconds(300), Lost, t =>
        {
            if (t == TimeSpan.FromSeconds(30)) _events.Drop();
            if (t == TimeSpan.FromSeconds(150)) _events.Raise(new MarketSignal.Live());
            if (t <= TimeSpan.FromSeconds(30) || t >= TimeSpan.FromSeconds(150)) PulseEvery10s(t);
        }), Is.True);
        Assert.That(LostAt(), Is.InRange(Now.AddSeconds(240), Now.AddSeconds(250)), "trusted again from 08:02:30, not lost on the alignment");
        await service.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task The_trust_counts_from_the_alignment_so_the_readings_get_the_whole_bound_to_reach_the_nodes_the_board_brings()
    {
        // The telemetry's index, and so the board, ten minutes behind; the readings queue and the pulse live long before the store.
        _wire.Board = BoardJson(order: false, heard: "2026-10-24T07:50:00Z");
        using var service = await StartAsync();
        _readings.Raise(new ReadingSignal.Live());
        Assert.That(await Run(TimeSpan.FromSeconds(260), Lost, t =>
        {
            if (t == TimeSpan.FromSeconds(100)) _events.Raise(new MarketSignal.Live());
            PulseEvery10s(t);
        }), Is.True);
        Assert.That(LostAt(), Is.InRange(Now.AddSeconds(190), Now.AddSeconds(200)), "a whole bound after the alignment at 08:01:40, not on it");
        await service.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task An_order_whose_wait_is_months_away_is_slept_towards_and_the_loop_keeps_deciding()
    {
        _wire.Board = BoardJson(order: false, node: false);
        using var service = await StartAsync();
        _events.Raise(new MarketSignal.Live());
        Assert.That(await Eventually(() => _wire.Reads == 1), Is.True);
        _events.Raise(Event("JobQueuedV9", "WindletMarket-Ordering-o-1", new JsonObject
        {
            ["TenantId"] = "operator", ["Asked"] = "own", ["Accepted"] = new JsonArray(new JsonObject { ["Offer"] = "own", ["PricePerSecond"] = 0, ["Model"] = "a device", ["DeviceNames"] = new JsonArray("a device") }), ["MemoryBytes"] = 8 * Gb, ["ComputeApi"] = "cuda", ["DeadlineSeconds"] = 5_000_000, ["QueuedAt"] = "2026-10-24T07:59:50Z"
        }, Meta("o-1", "operator")));
        await Run(TimeSpan.FromSeconds(30), () => false);
        Assert.That(service.ExecuteTask!.IsFaulted, Is.False);

        _events.Raise(Event("NodeRegisteredV1", "WindletMarket-Hosting-n-1", new JsonObject { ["TenantId"] = "operator", ["Name"] = "lab-a" }, Meta("n-1", "operator")));
        _events.Raise(Event("NodeStateChangedV1", "WindletMarket-Hosting-n-1", new JsonObject { ["State"] = "up" }, Meta("n-1")));
        _readings.Raise(new ReadingSignal.Live());
        _readings.Raise(new ReadingSignal.Reading("n-1", new JsonArray(Device()), Now.AddSeconds(30)));
        Assert.That(await Eventually(() => _wire.Commands.Any(c => c.Schema == "place-job")), Is.True);
        await service.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task A_realignment_on_a_board_behind_the_readings_does_not_lose_a_node_just_heard()
    {
        _wire.Board = BoardJson(order: false);
        using var service = await StartAsync();
        _events.Raise(new MarketSignal.Live());
        _readings.Raise(new ReadingSignal.Live());
        // The node reports every 10 s on the queue; the telemetry's index, and so the board, stays at 07:59:55.
        Assert.That(await Run(TimeSpan.FromSeconds(200), Lost, t =>
        {
            if (t.Ticks % TimeSpan.FromSeconds(10).Ticks == 0) _readings.Raise(new ReadingSignal.Reading("n-1", new JsonArray(Device()), Now + t));
            if (t == TimeSpan.FromSeconds(120)) _events.Drop();
            if (t == TimeSpan.FromSeconds(125)) _events.Raise(new MarketSignal.Live());
            PulseEvery10s(t);
        }), Is.False);
        Assert.That(_wire.Reads, Is.EqualTo(4), "aligned twice on each confirmation");
        await service.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task A_readings_queue_that_drops_breaks_the_trust_until_it_is_live_again()
    {
        _wire.Board = BoardJson(order: false);
        using var service = await StartAsync();
        _events.Raise(new MarketSignal.Live());
        _readings.Raise(new ReadingSignal.Live());
        Assert.That(await Run(TimeSpan.FromSeconds(200), Lost, t =>
        {
            if (t == TimeSpan.FromSeconds(60)) _readings.Drop();
            if (t == TimeSpan.FromSeconds(70)) _readings.Raise(new ReadingSignal.Live());
            PulseEvery10s(t);
        }), Is.True);
        Assert.That(LostAt(), Is.InRange(Now.AddSeconds(160), Now.AddSeconds(170)), "trusted again from 08:01:10");
        Assert.That(_readings.Subscriptions, Is.EqualTo(2));
        await service.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task A_dropped_subscription_decides_nothing_until_it_is_made_again_and_the_board_read_on_its_confirmation()
    {
        _events = new FakeEvents { DropFirst = true };
        _wire.Board = BoardJson(order: false);
        using var service = await StartAsync();
        Assert.That(await Eventually(() => _events.Subscriptions == 2), Is.True, "subscribed again after the drop");
        _events.Raise(new MarketSignal.Live());
        Assert.That(await Eventually(() => _wire.Reads == 1), Is.True);

        _events.Drop();
        Assert.That(await Eventually(() => _events.Subscriptions == 3), Is.True);
        _wire.Board = BoardJson();
        _readings.Raise(new ReadingSignal.Live());
        await Task.Delay(200);
        Assert.That(_wire.Commands, Is.Empty, "not aligned since the drop: what it holds may have missed what happened");

        _events.Raise(new MarketSignal.Live());
        Assert.That(await Eventually(() => _wire.Commands.Count == 1), Is.True, "the order queued while it was not subscribed, read off the board");
        Assert.That(_wire.Reads, Is.EqualTo(2));
        await service.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task A_node_free_for_the_notice_is_told_idle_when_the_clock_reaches_it_once_and_active_when_an_order_is_placed_on_it()
    {
        var board = JsonNode.Parse(BoardJson(order: false))!;
        board["settings"] = new JsonObject { ["market_idle_node_seconds"] = 60 };
        _wire.Board = board.ToJsonString();
        using var service = await StartAsync();
        _events.Raise(new MarketSignal.Live());
        Assert.That(await Run(TimeSpan.FromSeconds(90), () => _wire.Commands.Count == 1), Is.True);
        Assert.That(_wire.Commands.Single().Schema, Is.EqualTo("mark-node-idle"));
        Assert.That(_wire.Commands.Single().Time, Is.EqualTo(Now.AddSeconds(60)), "free since the alignment, when market-pm started watching, told on the timer and not before");
        var sent = JsonNode.Parse(_wire.Requests.Last(r => r.Method == "POST").Body!)!;
        var since = sent["data"]!["Since"]!.GetValue<string>();
        Assert.That(sent["data"]!.ToJsonString(), Is.EqualTo($$"""{"TenantId":"operator","Node":"lab-a","Since":"{{since}}"}"""));
        Assert.That(DateTime.Parse(since).ToUniversalTime(), Is.EqualTo(Now));

        _events.Raise(Event("NodeIdledV1", "WindletMarket-Hosting-n-1", new JsonObject { ["Since"] = since, ["IdledAt"] = since }, Meta("n-1", "operator")));
        await Run(TimeSpan.FromMinutes(5), () => false);
        Assert.That(_wire.Commands.Select(c => c.Schema), Is.EqualTo(new[] { "mark-node-idle", "send-idle-node-email" }), "its event folded: the stretch's email asked of the accounts' component, and not again in five minutes");
        await Run(TimeSpan.FromMinutes(6), () => false);
        Assert.That(_wire.Commands.Select(c => c.Schema), Is.EqualTo(new[] { "mark-node-idle", "send-idle-node-email", "send-idle-node-email" }), "nothing recorded ten minutes on: asked again, on the clock");
        _events.Raise(Event("IdleNodeEmailedV1", "WindletAccounting-ManagingAccount-operator", new JsonObject { ["Node"] = "lab-a", ["Since"] = since, ["MemberId"] = "operator", ["EmailedAt"] = since }, Meta("operator")));
        await Run(TimeSpan.FromMinutes(30), () => false);
        Assert.That(_wire.Commands.Count, Is.EqualTo(3), "recorded by the accounts' component: nothing more for the stretch");
        Assert.That(JsonNode.Parse(_wire.Requests.Last(r => r.Method == "POST").Body!)!["data"]!.ToJsonString(), Is.EqualTo($$"""{"TenantId":"operator","Node":"lab-a","Since":"{{since}}"}"""));

        _events.Raise(Queuing());
        Assert.That(await Eventually(() => _wire.Commands.Count == 4), Is.True);
        _events.Raise(Event("JobPlacedV1", "WindletMarket-Ordering-o-1", new JsonObject { ["NodeId"] = "n-1", ["Device"] = "gpu-0" }, Meta("o-1", "operator")));
        Assert.That(await Eventually(() => _wire.Commands.Count == 5), Is.True);
        Assert.That(_wire.Commands.Select(c => c.Schema), Is.EqualTo(new[] { "mark-node-idle", "send-idle-node-email", "send-idle-node-email", "place-job", "mark-node-active" }));
        Assert.That(JsonNode.Parse(_wire.Requests.Last(r => r.Method == "POST").Body!)!["data"]!.ToJsonString(), Is.EqualTo("""{"TenantId":"operator","Node":"lab-a"}"""));
        _events.Raise(Event("NodeIdleEndedV1", "WindletMarket-Hosting-n-1", new JsonObject { ["EndedAt"] = since }, Meta("n-1", "operator")));
        await Run(TimeSpan.FromMinutes(5), () => false);
        Assert.That(_wire.Commands.Count(c => c.Schema is "mark-node-idle" or "mark-node-active"), Is.EqualTo(2), "one of each for the stretch");
        await service.StopAsync(CancellationToken.None);
    }

    private async Task<MarketPmService> StartAsync()
    {
        var api = new PlatformApiClient(new Factory(_wire), _settings, _clock, NullLogger<PlatformApiClient>.Instance);
        var service = new MarketPmService(api, _events, _readings, _settings, _clock, _logs) { Resubscribe = TimeSpan.FromMilliseconds(10) };
        await service.StartAsync(CancellationToken.None);
        return service;
    }

    private static MarketSignal.Event Queuing() => Event("JobQueuedV9", "WindletMarket-Ordering-o-1", new JsonObject
    {
        ["TenantId"] = "operator", ["Asked"] = "own", ["Accepted"] = new JsonArray(new JsonObject { ["Offer"] = "own", ["PricePerSecond"] = 0, ["Model"] = "a device", ["DeviceNames"] = new JsonArray("a device") }), ["MemoryBytes"] = 8 * Gb, ["ComputeApi"] = "cuda", ["QueuedAt"] = "2026-10-24T07:59:50Z"
    }, Meta("o-1", "operator"));

    private void PulseEvery10s(TimeSpan t)
    {
        if (t.Ticks % TimeSpan.FromSeconds(10).Ticks == 0) _readings.Raise(new ReadingSignal.Pulse(Now + t));
    }

    private bool Lost() => _wire.Commands.Any(c => c.Schema == "mark-node-lost");

    private DateTime LostAt() => _wire.Commands.First(c => c.Schema == "mark-node-lost").Time;

    /// <summary>
    /// The clock moved a step at a time up to the bound, the loop given a moment after each, until the condition holds; before
    /// each step, what the test raises at that elapsed time.
    /// </summary>
    private async Task<bool> Run(TimeSpan upTo, Func<bool> until, Action<TimeSpan>? each = null)
    {
        for (var t = TimeSpan.Zero; t <= upTo; t += Step)
        {
            each?.Invoke(t);
            await Task.Delay(10);
            if (until()) return true;
            _clock.Advance(Step);
        }
        return until();
    }

    private static async Task<bool> Eventually(Func<bool> condition)
    {
        for (var i = 0; i < 250 && !condition(); i++) await Task.Delay(20);
        return condition();
    }
}
