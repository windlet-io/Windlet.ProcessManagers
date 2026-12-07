using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Windlet.ProcessManagers.MarketPm;

namespace Tests;

/// <summary>Answers are emailed through the same loop as invitations: read from their events and from the API's unsent ones, settled by what Accounting records.</summary>
public class SupportEmailProcessManagerTests
{
    private const string Account = "7c1e2d3f-4a5b-4c6d-8e9f-0a1b2c3d4e5f";
    private const string Reply = "a1b2c3d4-0000-4000-8000-000000000001";
    private static readonly DateTimeOffset Start = new(2026, 11, 2, 9, 0, 0, TimeSpan.Zero);
    private static readonly DateTime Now = Start.UtcDateTime;

    private FakeTimeProvider _clock = null!;
    private FakeWire _wire = null!;
    private MarketPmSettings _settings = null!;
    private FakeSupportEvents _events = null!;

    private sealed class FakeSupportEvents : FakeFeed<MarketSignal>, ISupportEmailEvents;

    [SetUp]
    public void SetUp()
    {
        _clock = new FakeTimeProvider(Start);
        _wire = new FakeWire { Board = """{"replies":[]}""" };
        _settings = new MarketPmSettings { BaasApiUrl = "https://api.windlet.test/", BaasApiKey = "pm-key", InvitationEmailsEnabled = true, AlignSettleSeconds = 0 };
        _events = new FakeSupportEvents();
    }

    [TearDown]
    public void TearDown() => _wire.Dispose();

    private static byte[] Bytes(string json) => Encoding.UTF8.GetBytes(json);
    private static MarketSignal.Event Posted(string reply = Reply) => new("SupportReplyPostedV3", $"{SupportEmailEvents.StreamPrefix}{Account}",
        Bytes($$"""{"ReplyId":"{{reply}}","Message":"looking now"}"""), Bytes($$"""{"$correlationId":"{{Account}}","$applies":"2026-11-02T09:00:00Z"}"""));

    private static async Task<bool> Eventually(Func<bool> holds)
    {
        for (var i = 0; i < 2000 && !holds(); i++) await Task.Delay(10);
        return holds();
    }

    private async Task<SupportEmailProcessManager> AlignedAsync()
    {
        var api = new PlatformApiClient(new Factory(_wire), _settings, _clock, NullLogger<PlatformApiClient>.Instance);
        var service = new SupportEmailProcessManager(_events, api, _settings, _clock, NullLogger<SupportEmailProcessManager>.Instance);
        await service.StartAsync(CancellationToken.None);
        var reads = _wire.Reads;
        _events.Raise(new MarketSignal.Live());
        Assert.That(await Eventually(() => _wire.Reads == reads + 1), Is.True);
        await Task.Delay(50);
        return service;
    }

    private IReadOnlyList<JsonNode> Sent() => _wire.Requests.Where(r => r.Method == "POST").Select(r => JsonNode.Parse(r.Body!)!).ToList();

    [Test]
    public void An_answer_is_read_from_its_event_the_account_from_the_metadata_expiring_a_week_after_it_was_posted()
    {
        var signal = Posted();
        Assert.That(SupportEmailEvents.Read(signal.Type, signal.Data, signal.Metadata),
            Is.EqualTo(new DueChange.Asked(new SupportReplyToEmail(Account, Reply, Now + SupportReplyToEmail.Within))));
    }

    [TestCase("SupportReplyEmailedV1")]
    [TestCase("SupportReplyEmailRejectedV1")]
    public void What_came_of_the_email_settles_it(string type) =>
        Assert.That(SupportEmailEvents.Read(type, Bytes($$"""{"ReplyId":"{{Reply}}"}"""), Bytes("{}")), Is.EqualTo(new DueChange.Settled(Reply)));

    [Test]
    public void An_account_closed_settles_what_waited_on_it_and_any_other_event_or_a_message_changes_nothing()
    {
        Assert.Multiple(() =>
        {
            Assert.That(SupportEmailEvents.Read("AccountClosedV1", Bytes("{}"), Bytes($$"""{"$correlationId":"{{Account}}"}""")), Is.EqualTo(new DueChange.OwnerClosed(Account)));
            Assert.That(SupportEmailEvents.Read("FeedbackSubmittedV2", Bytes($$"""{"FeedbackId":"{{Reply}}"}"""), Bytes("{}")), Is.Null);
            Assert.That(SupportEmailEvents.Read("SupportReplyPostedV2", Bytes($$"""{"ReplyId":"{{Reply}}"}"""), Bytes("{}")), Is.Null, "an answer from before answers were emailed");
            Assert.That(SupportEmailEvents.Read("SupportReplyPostedV3", Bytes("not json"), Bytes("{}")), Is.Null);
            Assert.That(SupportEmailEvents.Read("SupportReplyPostedV3", Bytes($$"""{"ReplyId":"{{Reply}}"}"""), Bytes("{}")), Is.Null, "no account named");
        });
    }

    [Test]
    public void Its_command_is_made_from_the_answer_on_the_accounts_route_so_a_second_send_is_the_same_command()
    {
        var command = new SupportReplyToEmail(Account, Reply).Command;
        Assert.Multiple(() =>
        {
            Assert.That((command.Schema, command.TenantId), Is.EqualTo(("send-support-reply-email", Account)));
            Assert.That(command.Id, Is.EqualTo(new SupportReplyToEmail(Account, Reply).Command.Id));
            Assert.That(command.Id, Is.Not.EqualTo(new SupportReplyToEmail(Account, "a1b2c3d4-0000-4000-8000-000000000002").Command.Id));
            Assert.That(command.Data["ReplyId"]!.GetValue<string>(), Is.EqualTo(Reply));
        });
    }

    [Test]
    public async Task An_answer_posted_is_sent_naming_the_process_manager_and_what_settles_it_ends_it()
    {
        using var service = await AlignedAsync();
        var before = service.Handled;
        _events.Raise(Posted());
        Assert.That(await Eventually(() => Sent().Count == 1), Is.True);
        var request = _wire.Requests.Single(r => r.Method == "POST");
        Assert.That(request.Headers["X-On-Behalf-Of"], Is.EqualTo(SupportEmailProcessManager.Sender));
        Assert.That(Sent()[0]["dataschema"]!.GetValue<string>(), Does.StartWith("send-support-reply-email"));

        Assert.That(await Eventually(() => service.Handled >= before + 2), Is.True, "the event and the answer to its send handled (Windlet.Ui#206)");
        var handled = service.Handled;
        _events.Raise(new MarketSignal.Event("SupportReplyEmailedV1", "s", Bytes($$"""{"ReplyId":"{{Reply}}"}"""), Bytes("{}")));
        Assert.That(await Eventually(() => service.Handled > handled), Is.True, "its settling event handled before the clock moves");
        _clock.Advance(DueQueue.Resend);
        await Task.Delay(50);
        Assert.That(Sent(), Has.Count.EqualTo(1), "settled: nothing more goes");
        await service.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task What_was_posted_while_it_was_down_is_read_with_its_week_counted_from_when_it_was_posted()
    {
        _wire.Board = new JsonObject { ["replies"] = new JsonArray(new JsonObject { ["reply_id"] = Reply, ["account"] = Account, ["posted_at"] = "2026-11-01T09:00:00Z" }) }.ToJsonString();
        using var service = await AlignedAsync();
        Assert.That(await Eventually(() => Sent().Count == 1), Is.True);

        var api = new PlatformApiClient(new Factory(_wire), _settings, _clock, NullLogger<PlatformApiClient>.Instance);
        var read = (await api.ListUnsentSupportRepliesAsync(CancellationToken.None))!.Single();
        Assert.That(read, Is.EqualTo(new SupportReplyToEmail(Account, Reply, new DateTime(2026, 11, 8, 9, 0, 0, DateTimeKind.Utc))));
        await service.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task A_read_rejected_by_the_resilience_handler_is_a_failed_read_never_a_crash()
    {
        var api = new PlatformApiClient(new Factory(new Rejecting()), _settings, _clock, NullLogger<PlatformApiClient>.Instance);
        Assert.That(await api.ListUnsentSupportRepliesAsync(CancellationToken.None), Is.Null);
    }

    private sealed class Rejecting : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new Polly.Timeout.TimeoutRejectedException();
    }

    [Test]
    public async Task Off_until_the_platform_has_its_sending_domain_it_reads_and_sends_nothing()
    {
        _settings.InvitationEmailsEnabled = false;
        var api = new PlatformApiClient(new Factory(_wire), _settings, _clock, NullLogger<PlatformApiClient>.Instance);
        using var service = new SupportEmailProcessManager(_events, api, _settings, _clock, NullLogger<SupportEmailProcessManager>.Instance);
        await service.StartAsync(CancellationToken.None);
        _events.Raise(new MarketSignal.Live());
        _events.Raise(Posted());
        await Task.Delay(100);
        Assert.That(_wire.Requests, Is.Empty);
    }
}
