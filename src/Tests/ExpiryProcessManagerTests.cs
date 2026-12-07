using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Windlet.ProcessManagers.MarketPm;

namespace Tests;

/// <summary>What is stored is deleted once it is due (Windlet.Ui#248), through the same loop as the draws: aligned on the API's list of what expires, asleep until the first is due, settled by its deletion, read again on whatever may move an expiry.</summary>
public class ExpiryProcessManagerTests
{
    private const string Account = "7c1e2d3f-4a5b-4c6d-8e9f-0a1b2c3d4e5f";
    private const string Order = "0b1c2d3e-0000-4000-8000-000000000001";
    private static readonly DateTimeOffset Start = new(2026, 12, 3, 9, 0, 0, TimeSpan.Zero);
    private static readonly DateTime Due = Start.UtcDateTime.AddHours(2);

    private FakeTimeProvider _clock = null!;
    private FakeWire _wire = null!;
    private MarketPmSettings _settings = null!;
    private FakeExpiryEvents _events = null!;

    private sealed class FakeExpiryEvents : FakeFeed<MarketSignal>, IExpiryEvents;

    [SetUp]
    public void SetUp()
    {
        _clock = new FakeTimeProvider(Start);
        _wire = new FakeWire { Board = """{"items":[]}""" };
        _settings = new MarketPmSettings { BaasApiUrl = "https://api.windlet.test/", BaasApiKey = "pm-key", ExpiryEnabled = true, AlignSettleSeconds = 0 };
        _events = new FakeExpiryEvents();
    }

    [TearDown]
    public void TearDown() => _wire.Dispose();

    private static byte[] Bytes(string json) => Encoding.UTF8.GetBytes(json);

    private static string Items(params (string? Key, string? Order, DateTime At)[] items) => new JsonObject
    {
        ["items"] = new JsonArray(items.Select(i => (JsonNode)new JsonObject { ["account"] = Account, ["key"] = i.Key, ["order"] = i.Order, ["expires_at"] = i.At.ToString("O") }).ToArray())
    }.ToJsonString();

    private static MarketSignal.Event Deleted(string key) => new("ObjectDeletedV1", $"{ExpiryEvents.AccountPrefix}{Account}",
        Bytes($$"""{"Key":"{{key}}","Bytes":10,"DeletedAt":"2026-12-03T11:00:00Z"}"""), Bytes($$"""{"$correlationId":"{{Account}}","tenant-id":"{{Account}}"}"""));

    private static MarketSignal.Event OnOrder(string type) => new(type, $"{ExpiryEvents.OrderingPrefix}{Order}", Bytes("""{"Reason":"it expired"}"""),
        Bytes($$"""{"$correlationId":"{{Order}}","tenant-id":"{{Account}}"}"""));

    private static MarketSignal.Event SettingSet(string type, string name) => new(type, $"{ExpiryEvents.PlatformPrefix}platform-001",
        Bytes($$"""{"Name":"{{name}}","Value":"30"}"""), Bytes("""{"$correlationId":"platform-001"}"""));

    private static async Task<bool> Eventually(Func<bool> holds)
    {
        for (var i = 0; i < 2000 && !holds(); i++) await Task.Delay(10);
        return holds();
    }

    private PlatformApiClient Api() => new(new Factory(_wire), _settings, _clock, NullLogger<PlatformApiClient>.Instance);

    private async Task<ExpiryProcessManager> AlignedAsync()
    {
        var service = new ExpiryProcessManager(_events, Api(), _settings, _clock, NullLogger<ExpiryProcessManager>.Instance);
        await service.StartAsync(CancellationToken.None);
        var reads = _wire.Reads;
        _events.Raise(new MarketSignal.Live());
        Assert.That(await Eventually(() => _wire.Reads == reads + 1), Is.True);
        await Task.Delay(50);
        return service;
    }

    private IReadOnlyList<JsonNode> Sent() => _wire.Requests.Where(r => r.Method == "POST").Select(r => JsonNode.Parse(r.Body!)!).ToList();

    [Test]
    public void A_deletion_settles_its_item_and_what_may_move_an_expiry_has_the_list_read_again()
    {
        Assert.Multiple(() =>
        {
            var deleted = Deleted("data/a.csv");
            Assert.That(ExpiryEvents.Read(deleted.Type, deleted.Data, deleted.Metadata), Is.EqualTo(new DueChange.Settled(StoredToExpire.IdOf(Account, "data/a.csv"))));
            foreach (var type in new[] { "OutputForgottenV1", "OutputExpiredV1" })
                Assert.That(ExpiryEvents.Read(type, OnOrder(type).Data, OnOrder(type).Metadata), Is.EqualTo(new DueChange.Settled(Order)));
            Assert.That(ExpiryEvents.Read("ObjectStoredV1", Bytes("{\"Key\":\"data/a.csv\",\"Bytes\":10}"), Deleted("k").Metadata), Is.EqualTo(new DueChange.Changed(StoredToExpire.IdOf(Account, "data/a.csv"))), "a key stored again is made anew");
            foreach (var type in new[] { "ObjectStoredV1", "ObjectKeepSetV1", "OutputKeepSetV1", "OutputsStoredV1", "OutputsStoredV2" })
                Assert.That(ExpiryEvents.Read(type, Bytes("{}"), Bytes("{}")), Is.EqualTo(new DueChange.Changed()), type);
            foreach (var type in new[] { "TenantSettingSetV1", "PlatformSettingSetV1" })
            {
                Assert.That(ExpiryEvents.Read(type, SettingSet(type, "storage.keep_days").Data, SettingSet(type, "storage.keep_days").Metadata), Is.EqualTo(new DueChange.Changed()));
                Assert.That(ExpiryEvents.Read(type, SettingSet(type, "storage.quota_bytes").Data, SettingSet(type, "storage.quota_bytes").Metadata), Is.Null, "another setting moves no expiry");
            }
            Assert.That(ExpiryEvents.Read("ObjectDeletedV1", Bytes("not json"), Deleted("k").Metadata), Is.Null);
            Assert.That(ExpiryEvents.Read("ObjectDeletedV1", Deleted("k").Data, Bytes("{}")), Is.Null, "no account named");
            Assert.That(ExpiryEvents.Read("JobFinishedV1", Bytes("{}"), Bytes("{}")), Is.Null);
        });
    }

    [Test]
    public void Two_keys_that_differ_by_case_are_two_items_and_the_deletion_of_one_settles_it_alone()
    {
        var queue = new DueQueue(10, TimeSpan.FromSeconds(5), "expiries");
        var due = Start.UtcDateTime.AddMinutes(-1);
        queue.Load([new StoredToExpire(Account, "Data.csv", null, due), new StoredToExpire(Account, "data.csv", null, due)], last: true);
        Assert.That(queue.Waiting, Is.EqualTo(2));
        var deleted = Deleted("data.csv");
        queue.Apply(ExpiryEvents.Read(deleted.Type, deleted.Data, deleted.Metadata)!);
        Assert.That(queue.Due(Start.UtcDateTime, out _).Select(c => c.Data["Key"]!.GetValue<string>()), Is.EqualTo(new[] { "Data.csv" }));
    }

    [Test]
    public void A_read_again_keeps_folding_what_a_read_under_way_already_waits_to_fold()
    {
        var queue = new DueQueue(10, TimeSpan.FromSeconds(5), "expiries");
        var due = Start.UtcDateTime.AddMinutes(-1);
        var item = new StoredToExpire(Account, "data/a.csv", null, due);
        queue.Reading();
        queue.Load([item], last: false);
        var deleted = Deleted("data/a.csv");
        queue.Apply(ExpiryEvents.Read(deleted.Type, deleted.Data, deleted.Metadata)!);
        queue.ReadingAgain();
        queue.Load([item], last: true);
        Assert.That(queue.Waiting, Is.Zero, "a read model behind the deletion does not bring it back");

        queue.Reading();
        queue.Load([item], last: false);
        queue.Apply(ExpiryEvents.Read(deleted.Type, deleted.Data, deleted.Metadata)!);
        queue.Unsettle(StoredToExpire.IdOf(Account, "data/a.csv"));
        queue.ReadingAgain();
        queue.Load([item with { ExpiresAt = due.AddDays(1) }], last: true);
        Assert.That(queue.Waiting, Is.EqualTo(1), "a key stored again after its deletion waits again");
    }

    [Test]
    public void Its_command_names_the_item_on_the_accounts_route_its_id_the_item_and_the_moment_it_expires()
    {
        var command = new StoredToExpire(Account, "data/a.csv", null, Due).Command;
        Assert.Multiple(() =>
        {
            Assert.That((command.Schema, command.Type, command.TenantId), Is.EqualTo(("expire-storage", "ExpireStorage", Account)));
            Assert.That(command.Data.ToJsonString(), Is.EqualTo(new JsonObject { ["TenantId"] = Account, ["Key"] = "data/a.csv" }.ToJsonString()));
            Assert.That(new StoredToExpire(Account, null, Order, Due).Command.Data.ToJsonString(), Is.EqualTo(new JsonObject { ["TenantId"] = Account, ["Order"] = Order }.ToJsonString()));
            Assert.That(command.Id, Is.EqualTo(new StoredToExpire(Account, "data/a.csv", null, Due).Command.Id));
            Assert.That(command.Id, Is.Not.EqualTo(new StoredToExpire(Account, "data/a.csv", null, Due.AddDays(1)).Command.Id), "a later value is a new command");
        });
    }

    [Test]
    public async Task It_sleeps_until_the_first_is_due_sends_it_naming_itself_and_its_deletion_ends_it()
    {
        _wire.Board = Items(("data/a.csv", null, Due), (null, Order, Due.AddHours(1)));
        using var service = await AlignedAsync();
        Assert.That(Sent(), Is.Empty, "nothing is due yet");

        _clock.Advance(Due - Start.UtcDateTime);
        Assert.That(await Eventually(() => Sent().Count == 1), Is.True);
        Assert.That(_wire.Requests.Single(r => r.Method == "POST").Headers["X-On-Behalf-Of"], Is.EqualTo(ExpiryProcessManager.Sender));
        Assert.That(Sent()[0]["data"]!["Key"]!.GetValue<string>(), Is.EqualTo("data/a.csv"));

        var handled = service.Handled;
        _events.Raise(Deleted("data/a.csv"));
        Assert.That(await Eventually(() => service.Handled > handled), Is.True);
        _clock.Advance(TimeSpan.FromHours(1));
        Assert.That(await Eventually(() => Sent().Count == 2), Is.True);
        Assert.That(Sent()[1]["data"]!["Order"]!.GetValue<string>(), Is.EqualTo(Order), "the output, once its own moment comes");
        Assert.That(Sent().Count(s => s["data"]!["Key"] is not null), Is.EqualTo(1), "deleted: the object goes no more");
        await service.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task A_setting_that_moves_an_expiry_has_the_list_read_again_and_another_change_meanwhile_waits_for_that_read()
    {
        using var service = await AlignedAsync();
        _clock.Advance(TimeSpan.FromSeconds(_settings.AlignAgainSeconds));
        Assert.That(await Eventually(() => _wire.Reads == 2), Is.True, "the alignment's second read");

        _wire.Board = Items(("data/a.csv", null, Start.UtcDateTime.AddMinutes(-1)));
        var handled = service.Handled;
        _events.Raise(SettingSet("TenantSettingSetV1", "storage.keep_days"));
        _events.Raise(OnOrder("ObjectStoredV1"));
        Assert.That(await Eventually(() => service.Handled >= handled + 2), Is.True);
        await Task.Delay(50);
        Assert.That(_wire.Reads, Is.EqualTo(2), "read a little later, as an alignment is");
        _clock.Advance(TimeSpan.FromSeconds(_settings.AlignAgainSeconds));
        Assert.That(await Eventually(() => Sent().Count == 1), Is.True, "what the read says is due goes at once");
        Assert.That(_wire.Reads, Is.EqualTo(3), "one read for both changes");
        Assert.That(_wire.Requests.Last(r => r.Method == "GET").Url, Does.Contain("/api/best/tenants/platform-001/queries/list-expiring-storage?limit=200"));
        await service.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task A_deletion_while_the_list_is_read_again_is_not_undone_by_a_read_model_behind_it()
    {
        using var service = await AlignedAsync();
        _clock.Advance(TimeSpan.FromSeconds(_settings.AlignAgainSeconds));
        Assert.That(await Eventually(() => _wire.Reads == 2), Is.True);

        _wire.Board = Items(("data/a.csv", null, Start.UtcDateTime.AddMinutes(-1)));
        var handled = service.Handled;
        _events.Raise(OnOrder("ObjectKeepSetV1"));
        _events.Raise(Deleted("data/a.csv"));
        Assert.That(await Eventually(() => service.Handled >= handled + 2), Is.True);
        _clock.Advance(TimeSpan.FromSeconds(_settings.AlignAgainSeconds));
        Assert.That(await Eventually(() => _wire.Reads == 3), Is.True);
        await Task.Delay(100);
        Assert.That(Sent(), Is.Empty, "its deletion folded onto the read");
        await service.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task A_read_that_fails_or_names_no_items_is_a_failed_read_and_a_damaged_item_is_none()
    {
        _wire.Board = """{"runs":[]}""";
        Assert.That(await Api().ListExpiringStorageAsync(CancellationToken.None), Is.Null);
        _wire.Board = new JsonObject
        {
            ["items"] = new JsonArray(
                new JsonObject { ["account"] = Account, ["key"] = "data/a.csv", ["order"] = null, ["expires_at"] = Due.ToString("O") },
                new JsonObject { ["account"] = Account, ["key"] = "both", ["order"] = Order, ["expires_at"] = Due.ToString("O") },
                new JsonObject { ["account"] = Account, ["key"] = null, ["order"] = null, ["expires_at"] = Due.ToString("O") },
                new JsonObject { ["key"] = "k", ["expires_at"] = Due.ToString("O") })
        }.ToJsonString();
        Assert.That(await Api().ListExpiringStorageAsync(CancellationToken.None), Is.EqualTo(new[] { new StoredToExpire(Account, "data/a.csv", null, Due) }));
    }

    [Test]
    public async Task Off_until_the_platform_expires_storage_it_reads_and_sends_nothing()
    {
        _settings.ExpiryEnabled = false;
        _wire.Board = Items(("data/a.csv", null, Start.UtcDateTime.AddDays(-1)));
        using var service = new ExpiryProcessManager(_events, Api(), _settings, _clock, NullLogger<ExpiryProcessManager>.Instance);
        await service.StartAsync(CancellationToken.None);
        _events.Raise(new MarketSignal.Live());
        await Task.Delay(100);
        Assert.That(_wire.Requests, Is.Empty);
    }

    [Test]
    public void Its_ceiling_a_day_must_be_at_least_one_only_while_it_is_on()
    {
        var settings = new MarketPmSettings { BaasApiUrl = "https://api.windlet.test/", BaasApiKey = "k", EventStoreLink = "esdb://x", BusLink = "amqp://x", ExpiriesPerDay = 0 };
        Assert.That(settings.Problems(), Is.Empty);
        settings.ExpiryEnabled = true;
        Assert.That(settings.Problems(), Does.Contain("ProcessManager:ExpiriesPerDay must be at least 1"));
    }
}
