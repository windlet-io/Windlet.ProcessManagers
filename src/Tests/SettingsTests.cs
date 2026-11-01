using Windlet.ProcessManagers.MarketPm;

namespace Tests;

/// <summary>market-pm refuses to start without the platform API, its credential, the event store and the broker, and ships dark.</summary>
public class SettingsTests
{
    [Test]
    public void It_ships_dark_and_refuses_to_start_without_the_api_its_credential_the_event_store_and_the_broker()
    {
        var settings = new MarketPmSettings();
        Assert.That(settings.DispatchEnabled, Is.False);
        Assert.That(settings.InvitationEmailsEnabled, Is.False);
        Assert.That(settings.Problems(), Is.EquivalentTo(new[]
        {
            "ProcessManager:BaasApiUrl is not an absolute URL", "ProcessManager:BaasApiKey is not set", "EVENTSTORE_LINK is not set", "BUS_LINK is not set"
        }));
    }

    [Test]
    public void Set_and_in_range_it_starts_with_the_markets_bounds()
    {
        var settings = new MarketPmSettings
        {
            BaasApiUrl = "http://localhost:5180", BaasApiKey = "k", EventStoreLink = "esdb://127.0.0.1:2113?tls=false", BusLink = "amqp://127.0.0.1"
        };
        Assert.That(settings.Problems(), Is.Empty);
        Assert.That(settings.ReadingsExchange, Is.EqualTo("windlet-readings"));
        Assert.That(settings.Rules, Is.EqualTo(new MarketRules(TimeSpan.FromSeconds(90), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(900), TimeSpan.FromSeconds(30))));
        settings.AlignSettleSeconds = 0;
        Assert.That(settings.Problems(), Is.Empty, "the board read as soon as the subscription is confirmed");
        settings.AlignSettleSeconds = -1;
        Assert.That(settings.Problems(), Is.EqualTo(new[] { "ProcessManager:AlignSettleSeconds must not be negative" }));
        (settings.AlignSettleSeconds, settings.RetrySeconds) = (2, 0);
        Assert.That(settings.Problems(), Is.EqualTo(new[] { "ProcessManager:RetrySeconds must be at least 1" }));
        (settings.RetrySeconds, settings.ReadingsExchange) = (5, " ");
        Assert.That(settings.Problems(), Is.EqualTo(new[] { "ProcessManager:ReadingsExchange is empty" }));
        (settings.ReadingsExchange, settings.InvitationEmailsPerDay) = ("windlet-readings", 0);
        Assert.That(settings.Problems(), Is.Empty, "the invitation emails are off: their settings stop nothing");
        settings.InvitationEmailsEnabled = true;
        Assert.That(settings.Problems(), Is.EqualTo(new[] { "ProcessManager:InvitationEmailsPerDay must be at least 1" }));
    }
}
