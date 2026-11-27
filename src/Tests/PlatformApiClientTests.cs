using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Windlet.ProcessManagers.MarketPm;
using static Tests.Boards;

namespace Tests;

/// <summary>
/// The platform API against a fake wire: the board read with the platform's credential on the platform's tenant; each command on
/// its account's route as a CloudEvent with its deterministic id, naming market-pm; a failure is null or false, never a guess.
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

    [TestCase(null, true)]
    [TestCase("open", true)]
    [TestCase("onboarding", false)]
    [TestCase("onboarded", false)]
    [TestCase("closed", false)]
    [TestCase("retired", false)]
    public async Task A_nodes_status_on_the_market_is_read_off_the_board(string? status, bool onMarket)
    {
        _wire.Board = BoardJson(status: status);
        var node = (await _api.ReadBoardAsync(CancellationToken.None))!.Nodes.Single();
        Assert.That((node.Status, node.OnMarket), Is.EqualTo((status, onMarket)));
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
        Assert.That((request.Method, request.Url), Is.EqualTo(("POST", "https://api.windlet.test/api/best/tenants/operator/commands")));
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
}
