using System.Text;
using System.Text.Json.Nodes;
using Windlet.ProcessManagers.MarketPm;
using static Tests.Boards;

namespace Tests;

/// <summary>
/// The market's events as Windlet.Market stores them, read into what they change: the order or node from <c>$correlationId</c>
/// (else the stream's key), the account from <c>tenant-id</c>, a time the event's own (else <c>$applies</c>); a deleted stream
/// is its order or node gone; anything else, or anything unreadable, is nothing. Then the readings exchange's two messages.
/// </summary>
public class MarketEventsTests
{
    private const string Order = "WindletMarket-Ordering-o-1";
    private const string Hosting = "WindletMarket-Hosting-n-1";

    [Test]
    public void The_platforms_own_nodes_only_set_is_folded_from_its_value_and_every_other_setting_is_nothing()
    {
        var stream = MarketEvents.SettingsStream("platform-001");
        MarketChange? Set(string name, string value) =>
            MarketEvents.Read("PlatformSettingSetV1", stream, Encoding.UTF8.GetBytes($$"""{"Name":"{{name}}","Value":"{{value}}","SetAt":"2026-10-24T08:00:00Z"}"""), Encoding.UTF8.GetBytes("{}"));
        Assert.That(stream, Is.EqualTo("WindletAccounting-ConfiguringPlatform-platform-001"), "Evento's stream: its category, its aggregate, the platform's id");
        Assert.That(Set("market.own_nodes_only", "1"), Is.EqualTo(new MarketChange.OwnNodesOnly(true)), "spec#290");
        Assert.That(Set("market.own_nodes_only", "0"), Is.EqualTo(new MarketChange.OwnNodesOnly(false)));
        Assert.That(Set("storage.input_seconds", "1800"), Is.Null, "a setting market-pm does not place by");
        Assert.That(MarketEvents.Read("PlatformSettingSetV1", stream, Encoding.UTF8.GetBytes("not json"), []), Is.Null);
    }

    [Test]
    public void A_job_queued_is_the_order_with_its_floors_and_its_account()
    {
        var change = Read("JobQueuedV1", Order, new JsonObject
        {
            ["TenantId"] = "Buyer", ["Size"] = "medium", ["Image"] = "x/y:1", ["DeadlineSeconds"] = 600, ["MemoryBytes"] = 8 * Gb, ["ComputeApi"] = "cuda",
            ["ComputeVersion"] = "12.4", ["PricePerSecond"] = 0.001, ["Currency"] = "GBP", ["SenderId"] = "u-1", ["SenderKind"] = "user",
            ["QueuedAt"] = "2026-10-24T07:59:50Z"
        }, Meta("o-1", "BUYER"));
        Assert.That(change, Is.EqualTo(new MarketChange.OrderQueued(new BoardOrder("o-1", "buyer", Now.AddSeconds(-10), 600, 8 * Gb, "cuda", "12.4", null, null, null, null))));
    }

    [Test]
    public void A_job_queued_on_its_eighth_version_is_the_order_that_lands_as_one_fact_so_no_decision_reads_it_without()
    {
        var change = Read("JobQueuedV8", Order, new JsonObject
        {
            ["TenantId"] = "Buyer", ["Size"] = "large", ["Image"] = "x/y:1", ["MemoryBytes"] = 32 * Gb, ["ComputeApi"] = "cuda", ["ComputeVersion"] = "12.8", ["DiskBytes"] = 50 * Gb, ["Port"] = 8080, ["Land"] = true,
            ["PricePerSecond"] = 0.001, ["Currency"] = "EUR", ["QueuedAt"] = "2026-10-24T07:59:50Z"
        }, Meta("o-1", "BUYER"));
        var queued = ((MarketChange.OrderQueued)change!).Order;
        Assert.That((queued.Land, queued.Port, queued.DiskBytes), Is.EqualTo((true, (int?)8080, (long?)50 * Gb)));
    }

    [Test]
    public void A_job_queued_on_its_ninth_version_by_an_offer_or_a_filter_is_the_order_with_the_floors_it_asked_for()
    {
        var change = Read("JobQueuedV9", Order, new JsonObject
        {
            ["TenantId"] = "Buyer", ["Asked"] = "cuda-24gb", ["Accepted"] = new JsonArray(new JsonObject { ["Offer"] = "rtx-3090", ["PricePerSecond"] = 0.00008 }),
            ["Image"] = "x/y:1", ["MemoryBytes"] = 24 * Gb, ["ComputeApi"] = "cuda", ["ComputeVersion"] = "12", ["HostMemoryBytes"] = 24 * Gb, ["DiskBytes"] = 50 * Gb,
            ["Land"] = false, ["Currency"] = "EUR", ["QueuedAt"] = "2026-10-24T07:59:50Z"
        }, Meta("o-1", "BUYER"));
        var queued = ((MarketChange.OrderQueued)change!).Order;
        Assert.That((queued.MemoryBytes, queued.ComputeVersion, queued.HostMemoryBytes, queued.DiskBytes, queued.Land), Is.EqualTo((24 * Gb, "12", (long?)24 * Gb, (long?)50 * Gb, false)));
    }

    [Test]
    public void A_job_queued_on_its_tenth_or_eleventh_version_is_the_order_with_its_node_floors()
    {
        var data = new JsonObject
        {
            ["TenantId"] = "Buyer", ["Size"] = "large", ["Image"] = "x/y:1", ["MemoryBytes"] = 32 * Gb, ["ComputeApi"] = "cuda", ["ComputeVersion"] = "12.8",
            ["HostMemoryBytes"] = 28 * Gb, ["DiskBytes"] = 100 * Gb, ["ImageRoomFloorBytes"] = 50 * Gb, ["DownloadFloorBytesPerSecond"] = 15_000_000,
            ["PricePerSecond"] = 0.00019, ["Currency"] = "EUR", ["QueuedAt"] = "2026-10-24T07:59:50Z"
        };
        foreach (var version in new[] { "JobQueuedV10", "JobQueuedV11" })
        {
            var queued = ((MarketChange.OrderQueued)Read(version, Order, data, Meta("o-1", "BUYER"))!).Order;
            Assert.That((queued.DiskBytes, queued.ImageRoomFloorBytes, queued.DownloadFloorBytesPerSecond), Is.EqualTo(((long?)100 * Gb, (long?)50 * Gb, (long?)15_000_000)), version);
        }
    }

    [Test]
    public void A_job_queued_on_its_second_version_is_the_order_with_its_host_memory_floor_too()
    {
        var floors = new JsonObject
        {
            ["TenantId"] = "Buyer", ["Size"] = "large", ["Image"] = "x/y:1", ["MemoryBytes"] = 32 * Gb, ["ComputeApi"] = "cuda", ["ComputeVersion"] = "12.8",
            ["HostMemoryBytes"] = 64 * Gb, ["PricePerSecond"] = 0.001, ["Currency"] = "EUR", ["QueuedAt"] = "2026-10-24T07:59:50Z"
        };
        Assert.That(Read("JobQueuedV2", Order, floors, Meta("o-1", "BUYER")),
            Is.EqualTo(new MarketChange.OrderQueued(new BoardOrder("o-1", "buyer", Now.AddSeconds(-10), null, 32 * Gb, "cuda", "12.8", null, null, null, null, 64 * Gb))));
        floors["HostMemoryBytes"] = null;
        Assert.That(((MarketChange.OrderQueued)Read("JobQueuedV2", Order, floors, Meta("o-1"))!).Order.HostMemoryBytes, Is.Null, "a size with no host floor");
    }

    [Test]
    public void The_orders_course_is_read_from_its_events_and_its_nodes_facts()
    {
        Assert.Multiple(() =>
        {
            Assert.That(Read("JobPlacedV1", Order, new JsonObject { ["NodeId"] = "n-1", ["Node"] = "lab-a", ["NodeTenantId"] = "op", ["Device"] = "gpu-0", ["PlacedAt"] = "2026-10-24T08:00:00Z" }, Meta("o-1")),
                Is.EqualTo(new MarketChange.OrderPlaced("o-1", "n-1", "gpu-0", Now)));
            Assert.That(Read("NodeFactReportedV1", Order, Fact("JobStarted"), Meta("o-1")), Is.EqualTo(new MarketChange.OrderStarted("o-1", Now)));
            Assert.That(Read("NodeFactReportedV1", Order, Fact("ImagePulling"), Meta("o-1")), Is.Null, "a fact that changes nothing supervised");
            Assert.That(Read("JobStoppingV1", Order, new JsonObject { ["Reason"] = "asked", ["AskedAt"] = "2026-10-24T08:00:00Z" }, Meta("o-1")),
                Is.EqualTo(new MarketChange.OrderStopping("o-1", Now)));
            Assert.That(Read("JobRequeuedV1", Order, new JsonObject { ["NodeId"] = "n-1", ["FactId"] = "f-1", ["Reason"] = "the node that ran it was restarted", ["Attempt"] = 2, ["RequeuedAt"] = "2026-10-24T08:00:00Z" }, Meta("o-1")),
                Is.EqualTo(new MarketChange.OrderRequeued("o-1", "n-1", 2, Now)));
            foreach (var fact in new[] { "JobFinished", "JobFailed", "JobStopped" })
                Assert.That(Read("NodeFactReportedV1", Order, Fact(fact), Meta("o-1")), Is.EqualTo(new MarketChange.OrderEnded("o-1", fact != "JobFailed")), fact);
            foreach (var type in new[] { "JobFailedV1", "JobStoppedV1" })
                Assert.That(Read(type, Order, new JsonObject { ["Reason"] = "r", ["EndedAt"] = "2026-10-24T08:00:00Z" }, Meta("o-1")), Is.EqualTo(new MarketChange.OrderEnded("o-1", type == "JobStoppedV1")), type);
        });
    }

    [Test]
    public void A_nodes_registration_state_and_key_are_read_from_its_hosting_stream()
    {
        Assert.Multiple(() =>
        {
            Assert.That(Read("NodeRegisteredV1", Hosting, new JsonObject { ["TenantId"] = "op", ["Name"] = "lab-a", ["KeyHash"] = "h", ["RegisteredAt"] = "2026-10-24T08:00:00Z" }, Meta("n-1", "op")),
                Is.EqualTo(new MarketChange.NodeRegistered("n-1", "op", "lab-a")));
            Assert.That(Read("NodeStateChangedV1", Hosting, new JsonObject { ["State"] = "up", ["ChangedAt"] = "2026-10-24T08:00:00Z" }, Meta("n-1")),
                Is.EqualTo(new MarketChange.NodeState("n-1", "up")));
            Assert.That(Read("NodeKeyReplacedV1", Hosting, new JsonObject { ["KeyHash"] = "h2", ["ReplacedAt"] = "2026-10-24T08:00:00Z" }, Meta("n-1")), Is.EqualTo(new MarketChange.NodeKey("n-1", true)));
            Assert.That(Read("NodeKeyRevokedV1", Hosting, new JsonObject { ["RevokedAt"] = "2026-10-24T08:00:00Z" }, Meta("n-1")), Is.EqualTo(new MarketChange.NodeKey("n-1", false)));
        });
    }

    [Test]
    public void A_fleet_nodes_onboarding_and_its_moves_on_the_market_are_read_from_its_hosting_stream()
    {
        Assert.Multiple(() =>
        {
            Assert.That(Read("NodeOnboardingStartedV1", Hosting, new JsonObject { ["TenantId"] = "fleet-001", ["Name"] = "verda-a100-1", ["TokenHash"] = "h", ["ExpiresAt"] = "2026-10-24T09:00:00Z", ["StartedAt"] = "2026-10-24T08:00:00Z" }, Meta("n-1", "fleet-001")),
                Is.EqualTo(new MarketChange.NodeOnboarding("n-1", "fleet-001", "verda-a100-1")));
            Assert.That(Read("NodeOnboardedV1", Hosting, new JsonObject { ["KeyHash"] = "h", ["OnboardedAt"] = "2026-10-24T08:01:00Z" }, Meta("n-1")), Is.EqualTo(new MarketChange.NodeStatus("n-1", "onboarded", true)));
            Assert.That(Read("NodeOpenedV1", Hosting, new JsonObject { ["OpenedAt"] = "2026-10-24T08:02:00Z" }, Meta("n-1")), Is.EqualTo(new MarketChange.NodeStatus("n-1", "open", null)));
            Assert.That(Read("NodeClosedV1", Hosting, new JsonObject { ["ClosedAt"] = "2026-10-24T08:03:00Z" }, Meta("n-1")), Is.EqualTo(new MarketChange.NodeStatus("n-1", "closed", null)));
            Assert.That(Read("NodeRetiredV1", Hosting, new JsonObject { ["RetiredAt"] = "2026-10-24T08:04:00Z" }, Meta("n-1")), Is.EqualTo(new MarketChange.NodeStatus("n-1", "retired", false)));
        });
    }

    [Test]
    public void With_no_correlation_the_streams_key_names_it_and_with_no_time_of_its_own_it_is_when_it_applied()
    {
        var change = Read("NodeFactReportedV1", Order, new JsonObject { ["NodeId"] = "n-1", ["FactType"] = "JobStarted" }, new JsonObject { ["$applies"] = "2026-10-24T08:00:00Z" });
        Assert.That(change, Is.EqualTo(new MarketChange.OrderStarted("o-1", Now)));
    }

    [Test]
    public void A_deleted_stream_is_its_order_or_node_gone()
    {
        Assert.That(MarketEvents.Read("$streamDeleted", Order, [], []), Is.EqualTo(new MarketChange.Deleted("o-1", null)));
        Assert.That(MarketEvents.Read("$streamDeleted", Hosting, [], []), Is.EqualTo(new MarketChange.Deleted(null, "n-1")));
        Assert.That(MarketEvents.Read("$streamDeleted", "WindletMarket-Other-x", [], []), Is.Null);
    }

    [Test]
    public void Any_other_event_and_one_it_cannot_read_change_nothing()
    {
        Assert.Multiple(() =>
        {
            Assert.That(Read("NodeReadingsReportedV1", Hosting, new JsonObject(), Meta("n-1")), Is.Null);
            Assert.That(Read("jobqueuedv1", Order, new JsonObject(), Meta("o-1")), Is.Null, "types are exact");
            Assert.That(MarketEvents.Read("JobQueuedV1", Order, "not json"u8, []), Is.Null);
            Assert.That(MarketEvents.Read("JobQueuedV1", Order, "[]"u8, []), Is.Null);
            Assert.That(Read("JobPlacedV1", Order, new JsonObject { ["NodeId"] = "n-1" }, Meta("o-1")), Is.Null, "a placement with no device");
        });
    }

    [Test]
    public void The_readings_exchange_carries_a_nodes_readings_and_the_edges_pulse_told_apart_by_type()
    {
        var reading = ReadingSignal.Read("NodeReadings", """{"tenantId":"op","nodeId":"n-1","node":"lab-a","driver":"550","devices":[{"id":"gpu-0"}],"receivedAt":"2026-10-24T08:00:00Z"}"""u8);
        Assert.That(reading, Is.TypeOf<ReadingSignal.Reading>());
        var r = (ReadingSignal.Reading)reading!;
        Assert.That((r.NodeId, r.Devices.ToJsonString(), r.ReceivedAt, r.HostMemoryBytes), Is.EqualTo(("n-1", """[{"id":"gpu-0"}]""", Now, (long?)null)));
        var giving = ReadingSignal.Read("NodeReadings", """{"nodeId":"n-1","devices":[],"hostMemoryBytes":31586676736,"receivedAt":"2026-10-24T08:00:00Z"}"""u8);
        Assert.That(((ReadingSignal.Reading)giving!).HostMemoryBytes, Is.EqualTo(31586676736), "the host memory the node's jobs share");
        var bounded = ReadingSignal.Read("NodeReadings", """{"nodeId":"n-1","devices":[],"imageBoundBytes":26843545600,"receivedAt":"2026-10-24T08:00:00Z"}"""u8);
        Assert.That(((ReadingSignal.Reading)bounded!).ImageBoundBytes, Is.EqualTo(26843545600), "the most an order's image may take on it");
        Assert.That(((ReadingSignal.Reading)giving).ImageBoundBytes, Is.Null, "a node that said none");
        var offering = ReadingSignal.Read("NodeReadings", """{"nodeId":"n-1","devices":[],"jobNetwork":true,"receivedAt":"2026-10-24T08:00:00Z"}"""u8);
        Assert.That((((ReadingSignal.Reading)offering!).JobNetwork, ((ReadingSignal.Reading)giving).JobNetwork), Is.EqualTo((true, false)), "offers a network; a node that said none does not");
        var floors = (ReadingSignal.Reading)ReadingSignal.Read("NodeReadings", """{"nodeId":"n-1","devices":[],"imageRoomBytes":5368709120,"downloadBytesPerSecond":2400000,"receivedAt":"2026-10-24T08:00:00Z"}"""u8)!;
        Assert.That((floors.ImageRoomBytes, floors.DownloadBytesPerSecond), Is.EqualTo(((long?)5368709120, (long?)2400000)), "the room on its engine's disk and its link");
        Assert.That((((ReadingSignal.Reading)giving).ImageRoomBytes, ((ReadingSignal.Reading)giving).DownloadBytesPerSecond), Is.EqualTo(((long?)null, (long?)null)));
        var lands = ReadingSignal.Read("NodeReadings", """{"nodeId":"n-1","devices":[],"jobLand":true,"receivedAt":"2026-10-24T08:00:00Z"}"""u8);
        Assert.That(((ReadingSignal.Reading)lands!).JobLand, Is.True);
        var ports = ReadingSignal.Read("NodeReadings", """{"nodeId":"n-1","devices":[],"jobPort":true,"receivedAt":"2026-10-24T08:00:00Z"}"""u8);
        Assert.That((((ReadingSignal.Reading)ports!).JobPort, ((ReadingSignal.Reading)giving).JobPort), Is.EqualTo((true, false)), "offers ports; a node that said none does not");
        var draining = ReadingSignal.Read("NodeReadings", """{"nodeId":"n-1","devices":[],"draining":true,"receivedAt":"2026-10-24T08:00:00Z"}"""u8);
        Assert.That((((ReadingSignal.Reading)draining!).Draining, ((ReadingSignal.Reading)giving).Draining), Is.EqualTo((true, false)), "draining to upgrade; a node that said none is not");
        var held = ReadingSignal.Read("NodeReadings", """{"nodeId":"n-1","devices":[],"held":true,"contract":0,"receivedAt":"2026-10-24T08:00:00Z"}"""u8);
        Assert.That((((ReadingSignal.Reading)held!).Held, ((ReadingSignal.Reading)giving).Held), Is.EqualTo((true, false)), "held by the edge for its contract; one it did not say of is not");
        var older = ReadingSignal.Read("NodeReadings", """{"nodeId":"n-1","devices":[],"hostMemoryBytes":31586676736,"smallestSize":"large","smallestMemoryBytes":34359738368,"receivedAt":"2026-10-24T08:00:00Z"}"""u8);
        Assert.That(((ReadingSignal.Reading)older!) with { Devices = ((ReadingSignal.Reading)giving).Devices }, Is.EqualTo(giving), "a reading from an edge that still names a smallest size is read, the field ignored");

        Assert.That(ReadingSignal.Read("EdgePulse", """{"pulseAt":"2026-10-24T08:00:00Z"}"""u8), Is.EqualTo(new ReadingSignal.Pulse(Now)));
        Assert.That(ReadingSignal.Read("EdgePulse", """{"nodeId":"n-1","devices":[],"receivedAt":"2026-10-24T08:00:00Z"}"""u8), Is.Null, "a pulse is not a reading");
        Assert.That(ReadingSignal.Read("Other", """{"pulseAt":"2026-10-24T08:00:00Z"}"""u8), Is.Null);
        Assert.That(ReadingSignal.Read("NodeReadings", "nope"u8), Is.Null);
    }

    internal static MarketSignal.Event Event(string type, string stream, JsonObject data, JsonObject? metadata = null) =>
        new(type, stream, Encoding.UTF8.GetBytes(data.ToJsonString()), metadata is null ? [] : Encoding.UTF8.GetBytes(metadata.ToJsonString()));

    internal static JsonObject Meta(string correlation, string? tenant = "buyer") => new()
    {
        ["$correlationId"] = correlation, ["tenant-id"] = tenant, ["$applies"] = "2026-10-24T08:00:00Z"
    };

    private static JsonObject Fact(string type) => new()
    {
        ["NodeId"] = "n-1", ["FactId"] = Guid.NewGuid().ToString(), ["FactType"] = type, ["Fact"] = new JsonObject(), ["ReportedAt"] = "2026-10-24T08:00:00Z"
    };

    private static MarketChange? Read(string type, string stream, JsonObject data, JsonObject? metadata)
    {
        var e = Event(type, stream, data, metadata);
        return MarketEvents.Read(e.Type, e.Stream, e.Data, e.Metadata);
    }

    [Test]
    public void A_job_queued_on_its_third_version_carries_the_disk_and_a_placement_on_its_second_the_time_and_the_disk()
    {
        var floors = new JsonObject
        {
            ["TenantId"] = "Buyer", ["MemoryBytes"] = 8 * Gb, ["ComputeApi"] = "cuda", ["DiskBytes"] = 100 * Gb, ["QueuedAt"] = "2026-10-24T07:59:50Z"
        };
        Assert.That(Read("JobQueuedV3", Order, floors, Meta("o-1", "BUYER")),
            Is.EqualTo(new MarketChange.OrderQueued(new BoardOrder("o-1", "buyer", Now.AddSeconds(-10), null, 8 * Gb, "cuda", null, null, null, null, null, null, 100 * Gb))));
        floors["ImageBytes"] = 9_050_000_000L;
        Assert.That(Read("JobQueuedV4", Order, floors, Meta("o-1", "BUYER")),
            Is.EqualTo(new MarketChange.OrderQueued(new BoardOrder("o-1", "buyer", Now.AddSeconds(-10), null, 8 * Gb, "cuda", null, null, null, null, null, null, 100 * Gb, ImageBytes: 9_050_000_000L))),
            "the fourth version adds the image's size");
        floors["Network"] = "sites";
        Assert.That(Read("JobQueuedV6", Order, floors, Meta("o-1", "BUYER")),
            Is.EqualTo(new MarketChange.OrderQueued(new BoardOrder("o-1", "buyer", Now.AddSeconds(-10), null, 8 * Gb, "cuda", null, null, null, null, null, null, 100 * Gb, ImageBytes: 9_050_000_000L, Network: "sites"))),
            "the sixth version adds the network");
        floors["Port"] = 11434;
        Assert.That(Read("JobQueuedV7", Order, floors, Meta("o-1", "BUYER")),
            Is.EqualTo(new MarketChange.OrderQueued(new BoardOrder("o-1", "buyer", Now.AddSeconds(-10), null, 8 * Gb, "cuda", null, null, null, null, null, null, 100 * Gb, ImageBytes: 9_050_000_000L, Network: "sites", Port: 11434))),
            "the seventh version adds the port");
        Assert.That(Read("JobPlacedV2", Order, new JsonObject { ["NodeId"] = "n-1", ["Device"] = "gpu-0", ["DiskBytes"] = 100 * Gb, ["PlacedAt"] = "2026-10-24T07:59:50Z" }, Meta("o-1", "buyer")),
            Is.EqualTo(new MarketChange.OrderPlaced("o-1", "n-1", "gpu-0", Now.AddSeconds(-10), 100 * Gb)));
        Assert.That(Read("JobPlacedV3", Order, new JsonObject { ["NodeId"] = "n-1", ["Device"] = "gpu-0", ["DiskBytes"] = 100 * Gb, ["Offer"] = "rtx-3090", ["Model"] = "RTX 3090", ["PricePerSecond"] = 0.00008, ["PlacedAt"] = "2026-10-24T07:59:50Z" }, Meta("o-1", "buyer")),
            Is.EqualTo(new MarketChange.OrderPlaced("o-1", "n-1", "gpu-0", Now.AddSeconds(-10), 100 * Gb)), "an order by an offer or a filter placed as one of its offers (spec#253) holds its device as any");
    }

    [Test]
    public void The_end_of_a_run_expects_an_output_and_its_storing_or_failing_settles_it()
    {
        Assert.That(Read("NodeFactReportedV1", Order, new JsonObject { ["FactType"] = "JobFinished" }, Meta("o-1", "buyer")), Is.EqualTo(new MarketChange.OrderEnded("o-1", true)));
        Assert.That(Read("NodeFactReportedV1", Order, new JsonObject { ["FactType"] = "JobStopped" }, Meta("o-1", "buyer")), Is.EqualTo(new MarketChange.OrderEnded("o-1", true)));
        Assert.That(Read("NodeFactReportedV1", Order, new JsonObject { ["FactType"] = "JobFailed" }, Meta("o-1", "buyer")), Is.EqualTo(new MarketChange.OrderEnded("o-1")));
        Assert.That(Read("NodeFactReportedV1", Order, new JsonObject { ["FactType"] = "JobFailed", ["Fact"] = """{"data":{"output_follows":true}}""" }, Meta("o-1", "buyer")), Is.EqualTo(new MarketChange.OrderEnded("o-1", true)));
        Assert.That(Read("NodeFactReportedV1", Order, new JsonObject { ["FactType"] = "JobFailed", ["Fact"] = "not json" }, Meta("o-1", "buyer")), Is.EqualTo(new MarketChange.OrderEnded("o-1")));
        Assert.That(Read("JobStoppedV1", Order, new JsonObject(), Meta("o-1", "buyer")), Is.EqualTo(new MarketChange.OrderEnded("o-1", true)));
        Assert.That(Read("JobFailedV1", Order, new JsonObject(), Meta("o-1", "buyer")), Is.EqualTo(new MarketChange.OrderEnded("o-1")));
        Assert.That(Read("OutputsStoredV1", Order, new JsonObject(), Meta("o-1", "buyer")), Is.EqualTo(new MarketChange.OutputSettled("o-1")));
        Assert.That(Read("OutputFailedV1", Order, new JsonObject(), Meta("o-1", "buyer")), Is.EqualTo(new MarketChange.OutputSettled("o-1")));
    }
}
