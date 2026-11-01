using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Windlet.ProcessManagers.MarketPm;

namespace Tests;

/// <summary>
/// Invitations are emailed: read from their events on the workspace's route, and from the API's unsent ones when the subscription is
/// confirmed and once more a little later; sent again only when a bound passes with nothing recorded, a ceiling a day, nothing at all
/// until it is on.
/// </summary>
public class InvitationProcessManagerTests
{
    private const string Workspace = "7c1e2d3f-4a5b-4c6d-8e9f-0a1b2c3d4e5f";
    private const string Elsewhere = "7c1e2d3f-4a5b-4c6d-8e9f-0a1b2c3d4e60";
    private const string Invitation = "a1b2c3d4-0000-4000-8000-000000000001";
    private static readonly DateTimeOffset Start = new(2026, 11, 1, 9, 0, 0, TimeSpan.Zero);
    private static readonly DateTime Now = Start.UtcDateTime;
    private static readonly TimeSpan Retry = TimeSpan.FromSeconds(5);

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
        _settings = new MarketPmSettings { BaasApiUrl = "https://api.windlet.test/", BaasApiKey = "pm-key", InvitationEmailsEnabled = true, AlignSettleSeconds = 0 };
        _events = new FakeInvitationEvents();
        _logs = new Logs<InvitationProcessManager>();
    }

    [TearDown]
    public void TearDown() => _wire.Dispose();

    private static InvitationToEmail One(int n = 1, string workspace = Workspace) => new(workspace, $"a1b2c3d4-0000-4000-8000-{n:D12}");
    private static byte[] Bytes(string json) => Encoding.UTF8.GetBytes(json);
    private static string Unsent(params InvitationToEmail[] invitations) =>
        new JsonObject { ["invitations"] = new JsonArray(invitations.Select(i => (JsonNode)new JsonObject { ["invitation_id"] = i.InvitationId, ["workspace_id"] = i.WorkspaceId }).ToArray()) }.ToJsonString();
    private static MarketSignal.Event Event(string type, InvitationToEmail invitation) => new(type, $"{InvitationEvents.StreamPrefix}{invitation.WorkspaceId}",
        Bytes($$"""{"InvitationId":"{{invitation.InvitationId}}","Email":"maria@example.com"}"""), Bytes($$"""{"$correlationId":"{{invitation.WorkspaceId}}"}"""));
    private static MarketSignal.Event Invited(InvitationToEmail invitation) => Event("MemberInvitedV1", invitation);
    private static InvitationChange.Invited Asked(InvitationToEmail invitation) => new(invitation);
    private static InvitationChange.Settled Settled(InvitationToEmail invitation) => new(invitation.InvitationId);

    private PlatformApiClient Api() => new(new Factory(_wire), _settings, _clock, NullLogger<PlatformApiClient>.Instance);

    private async Task<InvitationProcessManager> StartAsync()
    {
        var service = new InvitationProcessManager(_events, Api(), _settings, _clock, _logs);
        await service.StartAsync(CancellationToken.None);
        return service;
    }

    /// <summary>Started and aligned on what the API reads, with the read after it not yet due.</summary>
    private async Task<InvitationProcessManager> AlignedAsync()
    {
        var service = await StartAsync();
        var reads = _wire.Reads;
        _events.Raise(new MarketSignal.Live());
        Assert.That(await Eventually(() => _wire.Reads == reads + 1), Is.True);
        await Task.Delay(50);
        return service;
    }

    private static async Task<bool> Eventually(Func<bool> holds)
    {
        for (var i = 0; i < 400 && !holds(); i++) await Task.Delay(10);
        return holds();
    }

    /// <summary>What was in hand is handled before the clock moves.</summary>
    private async Task PassAsync(TimeSpan time)
    {
        await Task.Delay(50);
        _clock.Advance(time);
        await Task.Delay(50);
    }

    /// <summary>The bound passes again until what it should bring holds: an answer handled after the clock moved measures its window from then.</summary>
    private async Task<bool> PassUntilAsync(TimeSpan time, Func<bool> holds)
    {
        for (var i = 0; i < 20 && !holds(); i++) await PassAsync(time);
        return holds() || await Eventually(holds);
    }

    private IReadOnlyList<string> Emailed() => _wire.Requests.Where(r => r.Method == "POST").Select(r => JsonNode.Parse(r.Body!)!["data"]!["InvitationId"]!.GetValue<string>()).ToList();

    [Test]
    public void An_invitation_is_read_from_its_event_the_workspace_from_the_metadata_with_its_expiry()
    {
        var read = InvitationEvents.Read("MemberInvitedV1", Bytes($$"""{"InvitationId":"{{Invitation}}","ExpiresAt":"2026-11-08T09:00:00Z"}"""), Bytes($$"""{"$correlationId":"{{Workspace}}"}"""));

        Assert.That(read, Is.EqualTo(new InvitationChange.Invited(new InvitationToEmail(Workspace, Invitation, new DateTime(2026, 11, 8, 9, 0, 0, DateTimeKind.Utc)))));
    }

    [TestCase("InvitationEmailedV1")]
    [TestCase("InvitationEmailRejectedV1")]
    [TestCase("MemberJoinedV1")]
    [TestCase("InvitationDeclinedV1")]
    [TestCase("InvitationCancelledV1")]
    public void What_settles_an_invitation_is_read_from_its_event(string type) =>
        Assert.That(InvitationEvents.Read(type, Bytes($$"""{"InvitationId":"{{Invitation}}"}"""), Bytes("{}")), Is.EqualTo(new InvitationChange.Settled(Invitation)));

    [Test]
    public void A_workspace_closing_is_read_from_its_metadata() =>
        Assert.That(InvitationEvents.Read("WorkspaceClosedV1", Bytes("{}"), Bytes($$"""{"$correlationId":"{{Workspace}}"}""")), Is.EqualTo(new InvitationChange.WorkspaceClosed(Workspace)));

    [TestCase("MemberLeftV1", "{}", "{}", TestName = "Another_event_changes_nothing")]
    [TestCase("MemberInvitedV1", "{\"InvitationId\":\"x\"}", "{}", TestName = "An_invitation_with_no_workspace_asks_for_no_email")]
    [TestCase("MemberInvitedV1", "{}", "{\"$correlationId\":\"w\"}", TestName = "A_workspace_with_no_invitation_asks_for_no_email")]
    [TestCase("MemberInvitedV1", "not json", "{}", TestName = "A_body_that_is_not_json_asks_for_no_email")]
    [TestCase("InvitationEmailedV1", "{}", "{}", TestName = "An_email_of_no_invitation_settles_nothing")]
    [TestCase("WorkspaceClosedV1", "{}", "{}", TestName = "A_closing_of_no_workspace_closes_nothing")]
    public void What_names_nothing_changes_nothing(string type, string data, string metadata) =>
        Assert.That(InvitationEvents.Read(type, Bytes(data), Bytes(metadata)), Is.Null);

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
    public void An_invitation_is_sent_once_until_the_window_passes_with_nothing_recorded()
    {
        var mail = new InvitationMail(10, Retry);
        mail.Apply(Asked(One()));
        Assert.That(mail.NextDue(Now), Is.Null, "nothing sent yet holds no moment");

        var due = mail.Due(Now, out _).Single();
        Assert.That(mail.Due(Now, out var ceiling), Is.Empty, "held until its answer");
        Assert.That(ceiling, Is.Null);

        mail.Answered(due, true, Now);
        Assert.That(mail.NextDue(Now), Is.EqualTo(Now + InvitationMail.Resend));
        Assert.That(mail.Due(Now + InvitationMail.Resend - TimeSpan.FromSeconds(1), out _), Is.Empty);
        Assert.That(mail.Due(Now + InvitationMail.Resend, out _), Has.Count.EqualTo(1), "a provider that decided nothing recorded nothing");
    }

    [Test]
    public void A_command_the_API_did_not_take_is_tried_again_after_a_window_doubled_on_each_failure()
    {
        var mail = new InvitationMail(10, Retry);
        mail.Apply(Asked(One()));

        mail.Answered(mail.Due(Now, out _).Single(), false, Now);
        Assert.That(mail.NextDue(Now), Is.EqualTo(Now + Retry));
        var again = Now + Retry;
        mail.Answered(mail.Due(again, out _).Single(), false, again);
        Assert.That(mail.NextDue(again), Is.EqualTo(again + Retry + Retry));
        Assert.That(mail.Due(again + Retry, out _), Is.Empty);
    }

    [TestCase(true, TestName = "An_invitation_settled_is_not_sent")]
    [TestCase(false, TestName = "An_invitation_of_a_workspace_closed_is_not_sent")]
    public void An_invitation_that_waits_for_nothing_is_not_sent(bool settled)
    {
        var mail = new InvitationMail(10, Retry);
        mail.Apply(Asked(One(1)));
        mail.Apply(Asked(One(2, Elsewhere)));

        mail.Apply(settled ? Settled(One(1)) : new InvitationChange.WorkspaceClosed(Workspace));

        Assert.That(mail.Due(Now, out _).Select(c => c.TenantId), Is.EqualTo(new[] { Elsewhere }));
    }

    [Test]
    public void An_expiry_is_a_moment_past_which_no_email_goes()
    {
        var mail = new InvitationMail(10, Retry);
        var expires = Now + TimeSpan.FromMinutes(5);
        mail.Apply(Asked(One() with { ExpiresAt = expires }));

        Assert.That(mail.NextDue(Now), Is.EqualTo(expires));
        Assert.That(mail.Due(expires, out _), Is.Empty);
        Assert.That((mail.Waiting, mail.NextDue(expires)), Is.EqualTo((0, (DateTime?)null)));
    }

    [Test]
    public void The_days_ceiling_counts_different_invitations_says_so_once_and_a_retry_spends_nothing()
    {
        var mail = new InvitationMail(1, Retry);
        mail.Apply(Asked(One(1)));
        mail.Apply(Asked(One(2)));

        var first = mail.Due(Now, out var ceiling).Single();
        Assert.That(first.Data["InvitationId"]!.GetValue<string>(), Is.EqualTo(One(1).InvitationId));
        Assert.That(ceiling, Does.Contain("the day's 1 invitation emails"));
        mail.Answered(first, false, Now);
        Assert.That(mail.NextDue(Now), Is.EqualTo(Now + Retry));

        Assert.That(mail.Due(Now + Retry, out var told).Single().Data["InvitationId"]!.GetValue<string>(), Is.EqualTo(One(1).InvitationId), "a retry of one already counted today");
        Assert.That(told, Is.Null, "told once a day");
        mail.Apply(Settled(One(1)));
        Assert.That(mail.NextDue(Now + Retry), Is.Not.Null);

        var tomorrow = Now.Date.AddDays(1);
        Assert.That(mail.Due(tomorrow, out _).Single().Data["InvitationId"]!.GetValue<string>(), Is.EqualTo(One(2).InvitationId));
    }

    [Test]
    public void Those_held_by_the_ceiling_wake_it_at_the_next_day()
    {
        var mail = new InvitationMail(1, Retry);
        mail.Apply(Asked(One(1)));
        mail.Apply(Asked(One(2)));
        mail.Answered(mail.Due(Now, out _).Single(), true, Now);
        mail.Apply(Settled(One(1)));
        _ = mail.Due(Now + InvitationMail.Resend, out _);

        Assert.That(mail.NextDue(Now + InvitationMail.Resend), Is.EqualTo(Now.Date.AddDays(1)));
    }

    [Test]
    public void A_read_replaces_what_it_held_with_what_was_folded_since_on_it_until_the_last_read()
    {
        var mail = new InvitationMail(10, Retry);
        mail.Apply(Asked(One(9)));
        mail.Reading();
        mail.Apply(Asked(One(2)));
        mail.Apply(Settled(One(3)));

        mail.Load([One(1), One(3)], last: false);
        Assert.That(mail.Waiting, Is.EqualTo(2), "the first and what arrived since, not what it held nor what settled since");

        mail.Load([One(1), One(3), One(4)], last: true);
        Assert.That(mail.Waiting, Is.EqualTo(3), "the same folded onto the second");

        mail.Load([One(3)], last: true);
        Assert.That(mail.Waiting, Is.EqualTo(1), "the folding ended with the last read");
    }

    [Test]
    public async Task The_unsent_are_read_on_the_platforms_tenant_with_its_credential_and_their_expiry()
    {
        _wire.Board = $$"""{"invitations":[{"invitation_id":"{{Invitation}}","workspace_id":"{{Workspace}}","expires_at":"2026-11-08T09:00:00Z"},{"invitation_id":"","workspace_id":"w"}]}""";

        var unsent = await Api().ListUnsentInvitationsAsync(CancellationToken.None);

        Assert.That(unsent, Is.EqualTo(new[] { new InvitationToEmail(Workspace, Invitation, new DateTime(2026, 11, 8, 9, 0, 0, DateTimeKind.Utc)) }), "one that names nothing is no invitation");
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
        using var service = await AlignedAsync();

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
    public async Task It_decides_nothing_until_aligned_and_a_read_that_fails_is_tried_again_after_the_retry_window()
    {
        _settings.AlignSettleSeconds = 2;
        using var service = await StartAsync();

        _events.Raise(new MarketSignal.Live());
        _events.Raise(Invited(One()));
        await Task.Delay(100);
        Assert.That((_wire.Reads, Emailed().Count), Is.EqualTo((0, 0)), "the read is a little later, and nothing is sent before it");

        _wire.BoardStatus = HttpStatusCode.ServiceUnavailable;
        Assert.That(await PassUntilAsync(TimeSpan.FromSeconds(2), () => _wire.Reads >= 1), Is.True);
        Assert.That(Emailed(), Is.Empty);

        _wire.BoardStatus = HttpStatusCode.OK;

        Assert.That(await PassUntilAsync(TimeSpan.FromSeconds(_settings.RetrySeconds), () => Emailed().SequenceEqual([One().InvitationId])), Is.True, "what arrived since the confirmation is folded onto the read");
        await service.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task The_read_a_little_later_finds_what_the_first_was_too_early_to_show_and_then_it_reads_no_more()
    {
        _wire.NextBoards.Enqueue(Unsent());
        _wire.Board = Unsent(One());
        using var service = await AlignedAsync();
        Assert.That(Emailed(), Is.Empty);

        Assert.That(await PassUntilAsync(TimeSpan.FromSeconds(_settings.AlignAgainSeconds), () => Emailed().Count == 1), Is.True);
        _events.Raise(Event("InvitationEmailedV1", One()));
        await Task.Delay(100);

        await PassAsync(TimeSpan.FromMinutes(15));
        await PassAsync(TimeSpan.FromHours(2));
        Assert.That((_wire.Reads, Emailed().Count), Is.EqualTo((2, 1)), "no timer reads it again, and what is recorded is not sent again");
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
        Assert.That(await PassUntilAsync(TimeSpan.FromSeconds(5), () => _events.Subscriptions == 2), Is.True);
        _events.Raise(new MarketSignal.Live());

        Assert.That(await Eventually(() => Emailed().SequenceEqual([One(1).InvitationId, One(2).InvitationId])), Is.True, "the first is still held by the window");
        await service.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task A_command_taken_with_nothing_recorded_is_sent_again_when_its_window_passes_and_an_outcome_ends_it()
    {
        using var service = await AlignedAsync();
        _events.Raise(Invited(One()));
        Assert.That(await Eventually(() => Emailed().Count == 1), Is.True);

        Assert.That(await PassUntilAsync(InvitationMail.Resend, () => Emailed().Count == 2), Is.True, "Accounting's handler decided nothing: only time can retry it");

        _events.Raise(Event("InvitationEmailedV1", One()));
        await Task.Delay(100);
        await PassAsync(InvitationMail.Resend);
        await PassAsync(InvitationMail.Resend);

        Assert.That(Emailed(), Has.Count.EqualTo(2));
        await service.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task A_command_the_API_did_not_take_is_sent_again_after_the_retry_window_and_counted()
    {
        _wire.CommandStatus = HttpStatusCode.ServiceUnavailable;
        using var service = await AlignedAsync();
        _events.Raise(Invited(One()));
        Assert.That(await Eventually(() => Emailed().Count == 1), Is.True);
        Assert.That(await Eventually(() => service.FailedSends == 1), Is.True);

        _wire.CommandStatus = HttpStatusCode.Created;

        Assert.That(await PassUntilAsync(TimeSpan.FromSeconds(_settings.RetrySeconds), () => Emailed().Count == 2), Is.True);
        await service.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task A_send_the_API_never_answers_holds_nothing_else()
    {
        _wire.Hangs = "send-invitation-email";
        using var service = await AlignedAsync();

        _events.Raise(Invited(One(1)));
        Assert.That(await Eventually(() => Emailed().Count == 1), Is.True);
        _events.Raise(Invited(One(2, Elsewhere)));

        Assert.That(await Eventually(() => Emailed().Count == 2), Is.True, "the loop goes on, and another workspace's send goes out beside it");
        await service.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task A_flood_stops_at_the_days_ceiling_in_one_warning_and_the_rest_go_the_next_day_with_no_input()
    {
        _settings.InvitationEmailsPerDay = 1;
        using var service = await AlignedAsync();

        _events.Raise(Invited(One(1)));
        _events.Raise(Invited(One(2)));
        _events.Raise(Invited(One(3)));

        Assert.That(await Eventually(() => _logs.Lines.Any(l => l.Contains("the day's 1 invitation emails are sent"))), Is.True);
        Assert.That(Emailed(), Is.EqualTo(new[] { One(1).InvitationId }));
        _events.Raise(Event("InvitationEmailedV1", One(1)));
        await Task.Delay(50);
        Assert.That(_logs.Lines.Count(l => l.Contains("the day's 1 invitation emails are sent")), Is.EqualTo(1));

        Assert.That(await PassUntilAsync(TimeSpan.FromHours(15), () => Emailed().Contains(One(2).InvitationId)), Is.True);
        Assert.That(Emailed().Take(2), Is.EqualTo(new[] { One(1).InvitationId, One(2).InvitationId }));
        await service.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task A_full_read_is_followed_by_another_once_those_it_brought_are_done()
    {
        _settings.InvitationEmailsPerDay = 1000;
        var page = Enumerable.Range(1, InvitationMail.Page).Select(n => One(n)).ToArray();
        _wire.Board = Unsent(page);
        using var service = await AlignedAsync();
        Assert.That(await PassUntilAsync(TimeSpan.FromSeconds(_settings.AlignAgainSeconds), () => _wire.Reads == 2), Is.True);
        Assert.That(await Eventually(() => Emailed().Count == InvitationMail.Page), Is.True);

        _wire.Board = Unsent(One(1), One(InvitationMail.Page + 1));
        foreach (var invitation in page) _events.Raise(Event("InvitationEmailedV1", invitation));
        await Task.Delay(100);

        Assert.That(await PassUntilAsync(TimeSpan.FromSeconds(_settings.AlignAgainSeconds), () => Emailed().Contains(One(InvitationMail.Page + 1).InvitationId)), Is.True);
        Assert.That(_wire.Reads, Is.EqualTo(3));

        await PassAsync(InvitationMail.Resend);
        Assert.That(Emailed().Count(id => id == One(1).InvitationId), Is.EqualTo(1), "the read model was behind on one already emailed: its event is folded onto this read too");
        await service.StopAsync(CancellationToken.None);
    }
}
