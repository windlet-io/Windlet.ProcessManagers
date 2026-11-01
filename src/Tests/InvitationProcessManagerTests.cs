using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Windlet.ProcessManagers.MarketPm;

namespace Tests;

/// <summary>
/// Invitations are emailed: read from their event on the workspace's route, and from the API's unsent ones when the subscription is
/// confirmed and on the realign timer; one command per invitation within the window, a ceiling a day, nothing at all until it is on.
/// </summary>
public class InvitationProcessManagerTests
{
    private const string Workspace = "7c1e2d3f-4a5b-4c6d-8e9f-0a1b2c3d4e5f";
    private const string Invitation = "a1b2c3d4-0000-4000-8000-000000000001";
    private static readonly DateTimeOffset Start = new(2026, 11, 1, 9, 0, 0, TimeSpan.Zero);

    private FakeTimeProvider _clock = null!;
    private FakeWire _wire = null!;
    private MarketPmSettings _settings = null!;
    private FakeInvitationEvents _events = null!;
    private Logs<InvitationProcessManager> _logs = null!;

    private sealed class FakeInvitationEvents : FakeFeed<MarketSignal>, IInvitationEvents;

    [SetUp]
    public void SetUp()
    {
        _clock = new FakeTimeProvider(Start);
        _wire = new FakeWire { Board = """{"invitations":[]}""" };
        _settings = new MarketPmSettings { BaasApiUrl = "https://api.windlet.test/", BaasApiKey = "pm-key", InvitationEmailsEnabled = true };
        _events = new FakeInvitationEvents();
        _logs = new Logs<InvitationProcessManager>();
    }

    [TearDown]
    public void TearDown() => _wire.Dispose();

    private static InvitationToEmail One(int n = 1) => new(Workspace, $"a1b2c3d4-0000-4000-8000-{n:D12}");
    private static byte[] Bytes(string json) => Encoding.UTF8.GetBytes(json);
    private static string Unsent(params InvitationToEmail[] invitations) =>
        new JsonObject { ["invitations"] = new JsonArray(invitations.Select(i => (JsonNode)new JsonObject { ["invitation_id"] = i.InvitationId, ["workspace_id"] = i.WorkspaceId }).ToArray()) }.ToJsonString();
    private static MarketSignal.Event Invited(InvitationToEmail invitation) => new("MemberInvitedV1", $"{InvitationEvents.StreamPrefix}{invitation.WorkspaceId}",
        Bytes($$"""{"InvitationId":"{{invitation.InvitationId}}","Email":"maria@example.com"}"""), Bytes($$"""{"$correlationId":"{{invitation.WorkspaceId}}"}"""));

    private PlatformApiClient Api() => new(new Factory(_wire), _settings, _clock, NullLogger<PlatformApiClient>.Instance);

    private async Task<InvitationProcessManager> StartAsync()
    {
        var service = new InvitationProcessManager(_events, Api(), _settings, _clock, _logs);
        await service.StartAsync(CancellationToken.None);
        return service;
    }

    private static async Task<bool> Eventually(Func<bool> holds)
    {
        for (var i = 0; i < 400 && !holds(); i++) await Task.Delay(10);
        return holds();
    }

    /// <summary>Time passes only once the timer is waiting on it: a tick of a fake clock before then is lost.</summary>
    private async Task PassAsync(TimeSpan time)
    {
        await Task.Delay(50);
        _clock.Advance(time);
    }

    private IReadOnlyList<string> Emailed() => _wire.Requests.Where(r => r.Method == "POST").Select(r => JsonNode.Parse(r.Body!)!["data"]!["InvitationId"]!.GetValue<string>()).ToList();

    [Test]
    public void An_invitation_is_read_from_its_event_the_workspace_from_the_metadata()
    {
        var read = InvitationEvents.Invited("MemberInvitedV1", Bytes($$"""{"InvitationId":"{{Invitation}}"}"""), Bytes($$"""{"$correlationId":"{{Workspace}}"}"""));

        Assert.That(read, Is.EqualTo(new InvitationToEmail(Workspace, Invitation)));
    }

    [TestCase("MemberJoinedV1", "{}", "{}", TestName = "Another_event_asks_for_no_email")]
    [TestCase("MemberInvitedV1", "{\"InvitationId\":\"x\"}", "{}", TestName = "An_invitation_with_no_workspace_asks_for_no_email")]
    [TestCase("MemberInvitedV1", "{}", "{\"$correlationId\":\"w\"}", TestName = "A_workspace_with_no_invitation_asks_for_no_email")]
    [TestCase("MemberInvitedV1", "not json", "{}", TestName = "A_body_that_is_not_json_asks_for_no_email")]
    public void What_names_no_invitation_asks_for_no_email(string type, string data, string metadata) =>
        Assert.That(InvitationEvents.Invited(type, Bytes(data), Bytes(metadata)), Is.Null);

    [Test]
    public void The_command_has_the_same_id_each_time_and_goes_on_the_workspaces_route()
    {
        var command = One().Command;

        Assert.That((command.Schema, command.Type, command.TenantId), Is.EqualTo(("send-invitation-email", "SendInvitationEmail", Workspace)));
        Assert.That(command.Id, Is.EqualTo(One().Command.Id));
        Assert.That((command.Data["CorrelationId"]!.GetValue<string>(), command.Data["TenantId"]!.GetValue<string>(), command.Data["InvitationId"]!.GetValue<string>()),
            Is.EqualTo((Workspace, Workspace, One().InvitationId)));
    }

    [Test]
    public void An_invitation_seen_twice_within_the_window_sends_once_then_again_after_it()
    {
        var mailer = new InvitationMailer(10, _clock);

        Assert.That(mailer.Take(One(), out _), Is.True);
        Assert.That(mailer.Take(One(), out var refusal), Is.False);
        Assert.That(refusal, Is.Null, "seen again is no refusal");

        _clock.Advance(TimeSpan.FromMinutes(11));
        Assert.That(mailer.Take(One(), out _), Is.True, "what was not recorded by then is tried again");
    }

    [Test]
    public void The_days_ceiling_counts_different_invitations_and_a_retry_spends_nothing()
    {
        var mailer = new InvitationMailer(1, _clock);

        Assert.That(mailer.Take(One(1), out _), Is.True);
        Assert.That(mailer.Take(One(2), out var refusal), Is.False);
        Assert.That(refusal, Does.Contain("the day's 1 invitation emails"));

        _clock.Advance(TimeSpan.FromMinutes(11));
        Assert.That(mailer.Take(One(1), out _), Is.True, "a retry of one already counted today");

        _clock.Advance(TimeSpan.FromDays(1));
        Assert.That(mailer.Take(One(2), out _), Is.True, "the next day's alignment");
    }

    [Test]
    public async Task The_unsent_are_read_on_the_platforms_tenant_with_its_credential()
    {
        _wire.Board = $$"""{"invitations":[{"invitation_id":"{{Invitation}}","workspace_id":"{{Workspace}}"},{"invitation_id":"","workspace_id":"w"}]}""";

        var unsent = await Api().ListUnsentInvitationsAsync(CancellationToken.None);

        Assert.That(unsent, Is.EqualTo(new[] { new InvitationToEmail(Workspace, Invitation) }), "one that names nothing is no invitation");
        var request = _wire.Requests.Single();
        Assert.That(request.Url, Is.EqualTo("https://api.windlet.test/api/best/tenants/platform-001/queries/list-unsent-invitations"));
        Assert.That(request.Headers["X-Api-Key"], Is.EqualTo("pm-key"));
    }

    [TestCase(HttpStatusCode.InternalServerError, "oops", TestName = "A_read_the_API_refused_is_no_answer_never_nothing_unsent")]
    [TestCase(HttpStatusCode.OK, "not json", TestName = "A_read_that_is_not_json_is_no_answer_never_nothing_unsent")]
    [TestCase(HttpStatusCode.OK, "{}", TestName = "A_read_with_no_invitations_field_is_no_answer_never_nothing_unsent")]
    public async Task A_read_that_fails_is_no_answer(HttpStatusCode status, string body)
    {
        (_wire.BoardStatus, _wire.Board) = (status, body);

        Assert.That(await Api().ListUnsentInvitationsAsync(CancellationToken.None), Is.Null);
    }

    [Test]
    public async Task Off_it_reads_nothing_and_sends_nothing()
    {
        _settings.InvitationEmailsEnabled = false;

        using var service = await StartAsync();

        Assert.That(await Eventually(() => _logs.Lines.Any(l => l.Contains("invitation emails are off"))), Is.True);
        Assert.That((_events.Subscriptions, _wire.Requests.Count), Is.EqualTo((0, 0)));
        await service.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task An_invitation_on_the_stream_is_sent_once_on_its_workspaces_route_naming_the_process_manager()
    {
        using var service = await StartAsync();

        _events.Raise(Invited(One()));
        _events.Raise(Invited(One()));

        Assert.That(await Eventually(() => Emailed().Count >= 1), Is.True);
        await Task.Delay(50);
        var request = _wire.Requests.Single(r => r.Method == "POST");
        Assert.That(request.Url, Is.EqualTo($"https://api.windlet.test/api/best/tenants/{Workspace}/commands"));
        Assert.That(request.Headers["X-On-Behalf-Of"], Is.EqualTo("system:invitation-pm"));
        Assert.That(JsonNode.Parse(request.Body!)!["dataschema"]!.GetValue<string>(), Is.EqualTo("send-invitation-email/1.0"));
        await service.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task What_was_invited_while_it_was_down_is_sent_when_the_subscription_is_confirmed_and_again_after_a_drop()
    {
        _wire.Board = Unsent(One(1));
        using var service = await StartAsync();

        _events.Raise(new MarketSignal.Live());
        Assert.That(await Eventually(() => Emailed().SequenceEqual([One(1).InvitationId])), Is.True);

        _wire.Board = Unsent(One(1), One(2));
        _events.Drop();
        Assert.That(await Eventually(() => _logs.Lines.Any(l => l.Contains("the subscription dropped"))), Is.True);
        await PassAsync(TimeSpan.FromSeconds(5));
        Assert.That(await Eventually(() => _events.Subscriptions == 2), Is.True);
        _events.Raise(new MarketSignal.Live());

        Assert.That(await Eventually(() => Emailed().SequenceEqual([One(1).InvitationId, One(2).InvitationId])), Is.True, "the first is still held by the window");
        await service.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task A_command_the_API_did_not_take_is_sent_again_on_the_timer_at_once_past_any_window()
    {
        _wire.Board = Unsent(One());
        _wire.CommandStatus = HttpStatusCode.ServiceUnavailable;
        using var service = await StartAsync();

        _events.Raise(new MarketSignal.Live());
        Assert.That(await Eventually(() => Emailed().Count == 1), Is.True);
        _wire.CommandStatus = HttpStatusCode.Created;
        await PassAsync(TimeSpan.FromMinutes(_settings.InvitationRealignMinutes));

        Assert.That(await Eventually(() => Emailed().Count == 2), Is.True);
        await service.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task A_flood_stops_at_the_days_ceiling_in_words()
    {
        _settings.InvitationEmailsPerDay = 1;
        using var service = await StartAsync();

        _events.Raise(Invited(One(1)));
        _events.Raise(Invited(One(2)));

        Assert.That(await Eventually(() => _logs.Lines.Any(l => l.Contains("the day's 1 invitation emails are sent"))), Is.True);
        Assert.That(Emailed(), Is.EqualTo(new[] { One(1).InvitationId }));
        await service.StopAsync(CancellationToken.None);
    }
}
