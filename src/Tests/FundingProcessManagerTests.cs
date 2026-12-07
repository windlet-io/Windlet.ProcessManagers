using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Windlet.ProcessManagers.MarketPm;

namespace Tests;

/// <summary>An order that ended billed more than nothing draws that amount from its account's cash, through the same loop as the emails: read from the metering and from the API's undrawn runs, settled by the draw.</summary>
public class FundingProcessManagerTests
{
    private const string Account = "7c1e2d3f-4a5b-4c6d-8e9f-0a1b2c3d4e5f";
    private const string Order = "0b1c2d3e-0000-4000-8000-000000000001";
    private static readonly DateTimeOffset Start = new(2026, 11, 4, 9, 0, 0, TimeSpan.Zero);
    private static readonly DateTime Ended = new(2026, 11, 4, 8, 59, 0, DateTimeKind.Utc);

    private FakeTimeProvider _clock = null!;
    private FakeWire _wire = null!;
    private MarketPmSettings _settings = null!;
    private FakeFundingEvents _events = null!;

    private sealed class FakeFundingEvents : FakeFeed<MarketSignal>, IFundingEvents;

    [SetUp]
    public void SetUp()
    {
        _clock = new FakeTimeProvider(Start);
        _wire = new FakeWire { Board = """{"runs":[]}""" };
        _settings = new MarketPmSettings { BaasApiUrl = "https://api.windlet.test/", BaasApiKey = "pm-key", FundingDrawsEnabled = true, AlignSettleSeconds = 0 };
        _events = new FakeFundingEvents();
    }

    [TearDown]
    public void TearDown() => _wire.Dispose();

    private static byte[] Bytes(string json) => Encoding.UTF8.GetBytes(json);

    private static MarketSignal.Event Metered(long amount = 40_000, string order = Order, string cause = "job") => new("RunMeteredV1", $"{FundingEvents.OrderingPrefix}{order}",
        Bytes($$"""{"Seconds":100,"BilledSeconds":100,"Cause":"{{cause}}","PricePerSecond":0.0004,"AmountMillionths":{{amount}},"Currency":"EUR","NodeId":"n-1","StartedAt":"2026-11-04T08:57:20Z","EndedAt":"2026-11-04T08:59:00Z"}"""),
        Bytes($$"""{"$correlationId":"{{order}}","tenant-id":"{{Account}}","source":"market"}"""));

    private static MarketSignal.Event Drawn(string reference = Order, string kind = "compute") => new("CashDrawnV1", $"{FundingEvents.FundingPrefix}{Account}",
        Bytes($$"""{"Ref":"{{reference}}","Kind":"{{kind}}","Amount":40000,"Currency":"EUR","At":"2026-11-04T08:59:00Z"}"""), Bytes($$"""{"$correlationId":"{{Account}}"}"""));

    private static async Task<bool> Eventually(Func<bool> holds)
    {
        for (var i = 0; i < 2000 && !holds(); i++) await Task.Delay(10);
        return holds();
    }

    private PlatformApiClient Api() => new(new Factory(_wire), _settings, _clock, NullLogger<PlatformApiClient>.Instance);

    private async Task<FundingProcessManager> AlignedAsync()
    {
        var service = new FundingProcessManager(_events, Api(), _settings, _clock, NullLogger<FundingProcessManager>.Instance);
        await service.StartAsync(CancellationToken.None);
        var reads = _wire.Reads;
        _events.Raise(new MarketSignal.Live());
        Assert.That(await Eventually(() => _wire.Reads == reads + 1), Is.True);
        await Task.Delay(50);
        return service;
    }

    private IReadOnlyList<JsonNode> Sent() => _wire.Requests.Where(r => r.Method == "POST").Select(r => JsonNode.Parse(r.Body!)!).ToList();

    [Test]
    public void A_run_metered_at_an_amount_is_read_from_its_event_the_account_from_the_metadata()
    {
        var signal = Metered();
        Assert.That(FundingEvents.Read(signal.Type, signal.Data, signal.Metadata), Is.EqualTo(new DueChange.Asked(new RunToDraw(Account, Order, 40_000, "EUR", Ended))));
    }

    [Test]
    public void A_run_metered_at_nothing_waits_for_no_draw_and_a_damaged_event_changes_nothing()
    {
        Assert.Multiple(() =>
        {
            foreach (var nothing in new[] { Metered(0, cause: "node"), Metered(0) })
                Assert.That(FundingEvents.Read(nothing.Type, nothing.Data, nothing.Metadata), Is.Null, "billed nothing: nothing to draw");
            Assert.That(FundingEvents.Read("RunMeteredV1", Metered().Data, Bytes($$"""{"$correlationId":"{{Order}}"}""")), Is.Null, "no account named");
            Assert.That(FundingEvents.Read("RunMeteredV1", Bytes("""{"AmountMillionths":40000,"EndedAt":"2026-11-04T08:59:00Z"}"""), Metered().Metadata), Is.Null, "no currency");
            Assert.That(FundingEvents.Read("RunMeteredV1", Bytes("not json"), Metered().Metadata), Is.Null);
            Assert.That(FundingEvents.Read("JobFinishedV1", Metered().Data, Metered().Metadata), Is.Null);
        });
    }

    [Test]
    public void Its_draw_settles_it_and_a_draw_of_another_kind_does_not()
    {
        var drawn = Drawn();
        Assert.That(FundingEvents.Read(drawn.Type, drawn.Data, drawn.Metadata), Is.EqualTo(new DueChange.Settled(Order)));
        var storage = Drawn("2026-11.storage", "storage");
        Assert.That(FundingEvents.Read(storage.Type, storage.Data, storage.Metadata), Is.Null);
    }

    [Test]
    public void Its_command_is_made_from_the_order_on_the_accounts_route_so_a_second_send_is_the_same_command()
    {
        var command = new RunToDraw(Account, Order, 40_000, "EUR", Ended).Command;
        Assert.Multiple(() =>
        {
            Assert.That((command.Schema, command.Type, command.TenantId), Is.EqualTo(("draw-cash", "DrawCash", Account)));
            Assert.That(command.Id, Is.EqualTo(new RunToDraw(Account, Order, 40_000, "EUR", Ended).Command.Id));
            Assert.That(command.Id, Is.Not.EqualTo(new RunToDraw(Account, "0b1c2d3e-0000-4000-8000-000000000002", 40_000, "EUR", Ended).Command.Id));
            Assert.That(command.Data.ToJsonString(), Is.EqualTo(new JsonObject
            {
                ["TenantId"] = Account, ["Ref"] = Order, ["Kind"] = "compute", ["Amount"] = 40_000L, ["Currency"] = "EUR", ["At"] = "2026-11-04T08:59:00.0000000Z"
            }.ToJsonString()));
        });
    }

    [Test]
    public async Task A_run_metered_is_drawn_naming_the_process_manager_and_its_draw_ends_it()
    {
        using var service = await AlignedAsync();
        var before = service.Handled;
        _events.Raise(Metered());
        Assert.That(await Eventually(() => Sent().Count == 1), Is.True);
        Assert.That(_wire.Requests.Single(r => r.Method == "POST").Headers["X-On-Behalf-Of"], Is.EqualTo(FundingProcessManager.Sender));
        Assert.That(Sent()[0]["dataschema"]!.GetValue<string>(), Does.StartWith("draw-cash"));

        Assert.That(await Eventually(() => service.Handled >= before + 2), Is.True, "the event and the answer to its send handled (Windlet.Ui#206)");
        var handled = service.Handled;
        _events.Raise(Drawn());
        Assert.That(await Eventually(() => service.Handled > handled), Is.True, "the draw's event handled before the clock moves");
        _clock.Advance(DueQueue.Resend);
        await Task.Delay(50);
        Assert.That(Sent(), Has.Count.EqualTo(1), "drawn: nothing more goes");
        await service.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task A_draw_taken_and_not_yet_seen_is_sent_again_with_the_same_id_after_the_resend_window()
    {
        using var service = await AlignedAsync();
        var handled = service.Handled;
        _events.Raise(Metered());
        Assert.That(await Eventually(() => Sent().Count == 1), Is.True);
        // Its answer handled before the clock moves: an answer handled after would date the send from the later moment (Windlet.Ui#206).
        Assert.That(await Eventually(() => service.Handled >= handled + 2), Is.True, "the event and the answer handled");
        _clock.Advance(DueQueue.Resend);
        Assert.That(await Eventually(() => Sent().Count == 2), Is.True);
        Assert.That(Sent()[1]["id"]!.GetValue<string>(), Is.EqualTo(Sent()[0]["id"]!.GetValue<string>()), "a second send draws nothing more");
        await service.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task What_ended_while_it_was_down_is_read_from_the_undrawn_runs_and_drawn()
    {
        _wire.Board = new JsonObject
        {
            ["runs"] = new JsonArray(
                new JsonObject { ["order"] = Order, ["account"] = Account, ["amount"] = 40_000, ["currency"] = "EUR", ["ended_at"] = "2026-11-04T08:59:00Z" },
                new JsonObject { ["order"] = "damaged", ["account"] = Account, ["amount"] = 0, ["currency"] = "EUR", ["ended_at"] = "2026-11-04T08:59:00Z" })
        }.ToJsonString();
        Assert.That(await Api().ListUndrawnRunsAsync(CancellationToken.None), Is.EqualTo(new[] { new RunToDraw(Account, Order, 40_000, "EUR", Ended) }), "a run with nothing to draw is not one");

        using var service = await AlignedAsync();
        Assert.That(await Eventually(() => Sent().Count == 1), Is.True);
        Assert.That(_wire.Requests.First(r => r.Method == "GET").Url, Does.Contain("/queries/list-undrawn-runs?limit=200"));
        await service.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task A_read_that_fails_or_names_no_runs_is_a_failed_read()
    {
        var rejecting = new PlatformApiClient(new Factory(new Rejecting()), _settings, _clock, NullLogger<PlatformApiClient>.Instance);
        Assert.That(await rejecting.ListUndrawnRunsAsync(CancellationToken.None), Is.Null);
        _wire.Board = """{"replies":[]}""";
        Assert.That(await Api().ListUndrawnRunsAsync(CancellationToken.None), Is.Null);
    }

    private sealed class Rejecting : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new Polly.Timeout.TimeoutRejectedException();
    }

    [Test]
    public async Task Off_until_the_platform_draws_cash_it_reads_and_sends_nothing()
    {
        _settings.FundingDrawsEnabled = false;
        using var service = new FundingProcessManager(_events, Api(), _settings, _clock, NullLogger<FundingProcessManager>.Instance);
        await service.StartAsync(CancellationToken.None);
        _events.Raise(new MarketSignal.Live());
        _events.Raise(Metered());
        await Task.Delay(100);
        Assert.That(_wire.Requests, Is.Empty);
    }

    [Test]
    public void Its_ceiling_a_day_must_be_at_least_one_only_while_it_is_on()
    {
        var settings = new MarketPmSettings { BaasApiUrl = "https://api.windlet.test/", BaasApiKey = "k", EventStoreLink = "esdb://x", BusLink = "amqp://x", FundingDrawsPerDay = 0 };
        Assert.That(settings.Problems(), Is.Empty);
        settings.FundingDrawsEnabled = true;
        Assert.That(settings.Problems(), Does.Contain("ProcessManager:FundingDrawsPerDay must be at least 1"));
    }
}
