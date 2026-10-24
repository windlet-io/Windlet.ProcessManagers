using System.Collections.Concurrent;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Channels;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Windlet.ProcessManagers.MarketPm;
using static Tests.Boards;

namespace Tests;

/// <summary>
/// The platform API against a fake wire: the board read with the platform's credential on the platform's tenant; each command on
/// its account's route as a CloudEvent with its deterministic id, naming market-pm; a failure is null or false, never a guess.
/// Then the tick: dark it sends nothing, on it sends each decision once within the window. Then the loop: one of the market's
/// events wakes a look before the tick is due, any other is ignored, a confirmed subscription is a look, a dropped one is made again.
/// </summary>
public class PlatformApiClientTests
{
    private FakeWire _wire = null!;
    private MarketPmSettings _settings = null!;
    private PlatformApiClient _api = null!;

    [SetUp]
    public void SetUp()
    {
        _wire = new FakeWire();
        _settings = new MarketPmSettings { BaasApiUrl = "https://api.windlet.test/", BaasApiKey = "pm-key", DispatchEnabled = true };
        _api = new PlatformApiClient(new Factory(_wire), _settings, new FakeTimeProvider(Now), NullLogger<PlatformApiClient>.Instance);
    }

    [TearDown]
    public void TearDown() => _wire.Dispose();

    [Test]
    public async Task The_board_is_read_on_the_platforms_tenant_with_its_credential()
    {
        _wire.Board = BoardJson();
        var board = await _api.ReadBoardAsync(CancellationToken.None);
        Assert.That(board!.Orders.Single().Order, Is.EqualTo("o-1"));
        var request = _wire.Requests.Single();
        Assert.That((request.Method, request.Url), Is.EqualTo(("GET", "https://api.windlet.test/api/best/tenants/platform-001/queries/get-market-board")));
        Assert.That(request.Headers["X-Api-Key"], Is.EqualTo("pm-key"));
    }

    [TestCase(HttpStatusCode.ServiceUnavailable, "{}")]
    [TestCase(HttpStatusCode.OK, """{"orders":[]}""")]
    public async Task A_board_that_cannot_be_read_is_none(HttpStatusCode status, string body)
    {
        _wire.BoardStatus = status;
        _wire.Board = body;
        Assert.That(await _api.ReadBoardAsync(CancellationToken.None), Is.Null);
    }

    [Test]
    public async Task A_command_goes_to_its_accounts_route_as_a_cloud_event_naming_market_pm()
    {
        var place = Decide(Of([Queued()], [Node()])).Single();
        Assert.That(await _api.SendAsync(place, CancellationToken.None), Is.True);

        var request = _wire.Requests.Single();
        Assert.That((request.Method, request.Url), Is.EqualTo(("POST", "https://api.windlet.test/api/best/tenants/buyer/commands")));
        Assert.That((request.Headers["X-Api-Key"], request.Headers["X-On-Behalf-Of"]), Is.EqualTo(("pm-key", "system:market-pm")));
        var envelope = JsonNode.Parse(request.Body!)!;
        Assert.Multiple(() =>
        {
            Assert.That(envelope["id"]!.GetValue<string>(), Is.EqualTo(place.Id));
            Assert.That((envelope["type"]!.GetValue<string>(), envelope["dataschema"]!.GetValue<string>()), Is.EqualTo(("PlaceJob", "place-job/1.0")));
            Assert.That(envelope["specversion"]!.GetValue<string>(), Is.EqualTo("1.0"));
            Assert.That(DateTime.Parse(envelope["time"]!.GetValue<string>()).ToUniversalTime(), Is.EqualTo(Now));
            Assert.That(envelope["data"]!.ToJsonString(), Is.EqualTo(place.Data.ToJsonString()));
        });
    }

    [Test]
    public async Task A_command_the_api_does_not_take_is_not_sent()
    {
        _wire.CommandStatus = HttpStatusCode.BadRequest;
        Assert.That(await _api.SendAsync(Decide(Of([Queued()], [Node()])).Single(), CancellationToken.None), Is.False);
    }

    [Test]
    public async Task Dark_it_decides_and_sends_nothing()
    {
        _settings.DispatchEnabled = false;
        _wire.Board = BoardJson();
        var service = Service();
        Assert.That((await service.TickAsync(CancellationToken.None)).Single().Schema, Is.EqualTo("place-job"), "what it would send");
        Assert.That(_wire.Requests.Count(r => r.Method == "POST"), Is.Zero);
    }

    [Test]
    public async Task On_it_sends_each_decision_once_within_the_window_and_tries_a_failed_one_again()
    {
        _wire.Board = BoardJson();
        _wire.CommandStatus = HttpStatusCode.ServiceUnavailable;
        var service = Service();
        Assert.That(await service.TickAsync(CancellationToken.None), Is.Empty);
        Assert.That(service.FailedSends, Is.EqualTo(1));

        _wire.CommandStatus = HttpStatusCode.Created;
        Assert.That((await service.TickAsync(CancellationToken.None)).Single().Schema, Is.EqualTo("place-job"), "the next tick is the retry");
        Assert.That(await service.TickAsync(CancellationToken.None), Is.Empty, "the board does not show it yet: held, not sent again");
        Assert.That(_wire.Requests.Count(r => r.Method == "POST"), Is.EqualTo(2));
    }

    [Test]
    public async Task A_board_it_could_not_read_breaks_the_telemetrys_trust_so_no_node_is_lost_for_the_apis_outage()
    {
        var board = JsonNode.Parse(BoardJson())!.AsObject();
        board["orders"] = new JsonArray();
        _wire.Board = board.ToJsonString();
        var clock = new FakeTimeProvider(Now);
        var service = Service(clock);
        Assert.That(await service.TickAsync(CancellationToken.None), Is.Empty, "the telemetry counted as current from here");

        _wire.BoardStatus = HttpStatusCode.ServiceUnavailable;
        clock.Advance(TimeSpan.FromSeconds(100));
        Assert.That(await service.TickAsync(CancellationToken.None), Is.Empty);

        // The API back: the node could not report through it while it was down, and its readings are 105 s old.
        _wire.BoardStatus = HttpStatusCode.OK;
        board["telemetry"]!["pulse_at"] = "2026-10-24T08:01:38Z";
        _wire.Board = board.ToJsonString();
        Assert.That(await service.TickAsync(CancellationToken.None), Is.Empty, "not lost: the silence is counted again from the first read");

        // A whole bound of good reads later, a node still silent is lost.
        clock.Advance(TimeSpan.FromSeconds(90));
        board["telemetry"]!["pulse_at"] = "2026-10-24T08:03:08Z";
        _wire.Board = board.ToJsonString();
        Assert.That((await service.TickAsync(CancellationToken.None)).Single().Schema, Is.EqualTo("mark-node-lost"));
    }

    [Test]
    public void The_events_that_can_make_a_command_due_wake_it_and_the_rest_are_ignored()
    {
        foreach (var type in new[] { "JobQueuedV1", "JobFailedV1", "JobStoppedV1", "NodeFactReportedV1", "NodeStateChangedV1", "NodeRegisteredV1", "NodeKeyReplacedV1", "NodeKeyRevokedV1" })
            Assert.That(MarketEvents.Why(type), Is.Not.Null, type);
        foreach (var type in new[] { "JobPlacedV1", "JobStoppingV1", "NodeReadingsReportedV1", "PositionSaved", "jobqueuedv1" })
            Assert.That(MarketEvents.Why(type), Is.Null, type);
    }

    [Test]
    public async Task An_event_wakes_a_look_before_the_tick_and_one_it_ignores_does_not()
    {
        var events = new FakeEvents();
        using var service = Looping(events);
        _wire.Board = EmptyBoardJson();
        await service.StartAsync(CancellationToken.None);
        Assert.That(await Eventually(() => _wire.Requests.Any(r => r.Method == "GET")), Is.True, "the look on start");

        _wire.Board = BoardJson();
        events.Raise(new MarketSignal.Event("JobPlacedV1", "WindletMarket-Ordering-o-0"));
        await Task.Delay(500);
        Assert.That(_wire.Requests.Count(r => r.Method == "GET"), Is.EqualTo(1), "an event it ignores makes no look");

        events.Raise(new MarketSignal.Event("JobQueuedV1", "WindletMarket-Ordering-o-1"));
        Assert.That(await Eventually(() => _wire.Requests.Any(r => r.Method == "POST")), Is.True, "placed on the event, an hour before the tick");
        await service.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task A_confirmed_subscription_is_a_look_and_a_dropped_one_is_made_again_from_the_end()
    {
        var events = new FakeEvents { DropFirst = true };
        using var service = Looping(events);
        _wire.Board = EmptyBoardJson();
        await service.StartAsync(CancellationToken.None);
        Assert.That(await Eventually(() => events.Subscriptions == 2), Is.True, "subscribed again after the drop");

        // What was queued while it was not subscribed is read on the look the confirmation makes.
        _wire.Board = BoardJson();
        events.Raise(new MarketSignal.Live());
        Assert.That(await Eventually(() => _wire.Requests.Any(r => r.Method == "POST")), Is.True);
        await service.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task An_event_that_arrives_while_it_waits_for_the_board_gets_a_look_of_its_own()
    {
        var events = new FakeEvents();
        using var service = Looping(events);
        _settings.SettleMilliseconds = 1000;
        _wire.Board = BoardJson();
        // The look on start and the look the first event makes read a board without the order; it reaches the board later.
        _wire.NextBoards.Enqueue(EmptyBoardJson());
        _wire.NextBoards.Enqueue(EmptyBoardJson());
        await service.StartAsync(CancellationToken.None);
        Assert.That(await Eventually(() => _wire.Requests.Any(r => r.Method == "GET")), Is.True, "the look on start");

        events.Raise(new MarketSignal.Event("NodeStateChangedV1", "WindletMarket-Hosting-n-1"));
        Assert.That(await Eventually(() => service.Wakes == 1), Is.True, "the first event taken: it waits for the board");
        events.Raise(new MarketSignal.Event("JobQueuedV1", "WindletMarket-Ordering-o-1"));
        Assert.That(await Eventually(() => _wire.Requests.Any(r => r.Method == "POST")), Is.True, "the order's own look, not the tick an hour away");
        await service.StopAsync(CancellationToken.None);
    }

    private MarketPmService Service(FakeTimeProvider? clock = null) => new(_api, new FakeEvents(), _settings, clock ?? new FakeTimeProvider(Now), NullLogger<MarketPmService>.Instance);

    /// <summary>The whole loop on the system clock, its tick an hour away: only an event can make it look again.</summary>
    private MarketPmService Looping(FakeEvents events)
    {
        _settings.TickSeconds = 3600;
        _settings.SettleMilliseconds = 0;
        return new MarketPmService(_api, events, _settings, TimeProvider.System, NullLogger<MarketPmService>.Instance) { Resubscribe = TimeSpan.FromMilliseconds(10) };
    }

    private static async Task<bool> Eventually(Func<bool> condition)
    {
        for (var i = 0; i < 250 && !condition(); i++) await Task.Delay(20);
        return condition();
    }

    private static string EmptyBoardJson()
    {
        var board = JsonNode.Parse(BoardJson())!.AsObject();
        board["orders"] = new JsonArray();
        return board.ToJsonString();
    }

    private static string BoardJson() => new JsonObject
    {
        ["orders"] = new JsonArray(new JsonObject
        {
            ["order"] = "o-1", ["tenant_id"] = "buyer", ["queued_at"] = "2026-10-24T07:59:50Z", ["memory_bytes"] = 8 * Gb, ["compute_api"] = "cuda"
        }),
        ["nodes"] = new JsonArray(new JsonObject
        {
            ["node_id"] = "n-1", ["tenant_id"] = "operator", ["name"] = "lab-a", ["state"] = "up", ["holds_key"] = true,
            ["heard_at"] = "2026-10-24T07:59:55Z", ["devices"] = new JsonArray(Device())
        }),
        ["telemetry"] = new JsonObject { ["pulse_at"] = "2026-10-24T07:59:58Z", ["caught_up"] = true }
    }.ToJsonString();

    private sealed record Seen(string Method, string Url, Dictionary<string, string> Headers, string? Body);

    private sealed class FakeWire : HttpMessageHandler
    {
        public ConcurrentQueue<Seen> Requests { get; } = [];
        public string Board { get; set; } = "{}";
        /// <summary>The boards the next reads answer, in turn, before <see cref="Board"/>.</summary>
        public ConcurrentQueue<string> NextBoards { get; } = [];
        public HttpStatusCode BoardStatus { get; set; } = HttpStatusCode.OK;
        public HttpStatusCode CommandStatus { get; set; } = HttpStatusCode.Created;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var headers = request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value));
            var response = request.Method == HttpMethod.Get
                ? new HttpResponseMessage(BoardStatus) { Content = new StringContent(NextBoards.TryDequeue(out var next) ? next : Board, Encoding.UTF8, "application/json") }
                : new HttpResponseMessage(CommandStatus) { Content = new StringContent("""{"id":"o-1"}""", Encoding.UTF8, "application/json") };
            Requests.Enqueue(new Seen(request.Method.Method, request.RequestUri!.ToString(), headers, request.Content is null ? null : await request.Content.ReadAsStringAsync(ct)));
            return response;
        }
    }

    /// <summary>The market's events as the test raises them; the first subscription drops when asked to.</summary>
    private sealed class FakeEvents : IMarketEvents
    {
        private readonly Channel<MarketSignal> _signals = Channel.CreateUnbounded<MarketSignal>();
        private int _subscriptions;
        public bool DropFirst { get; init; }
        public int Subscriptions => Volatile.Read(ref _subscriptions);

        public void Raise(MarketSignal signal) => _signals.Writer.TryWrite(signal);

        public async IAsyncEnumerable<MarketSignal> SubscribeAsync([EnumeratorCancellation] CancellationToken ct)
        {
            if (Interlocked.Increment(ref _subscriptions) == 1 && DropFirst) throw new IOException("the store went away");
            await foreach (var signal in _signals.Reader.ReadAllAsync(ct)) yield return signal;
        }
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
}
