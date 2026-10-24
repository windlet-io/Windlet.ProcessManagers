using Windlet.ProcessManagers.MarketPm;

namespace Tests;

/// <summary>market-pm refuses to start without the platform API and its credential, and ships dark.</summary>
public class SettingsTests
{
    [Test]
    public void It_ships_dark_and_refuses_to_start_without_the_api_and_its_credential()
    {
        var settings = new MarketPmSettings();
        Assert.That(settings.DispatchEnabled, Is.False);
        Assert.That(settings.Problems(), Is.EquivalentTo(new[] { "ProcessManager:BaasApiUrl is not an absolute URL", "ProcessManager:BaasApiKey is not set" }));
    }

    [Test]
    public void Set_and_in_range_it_starts_with_the_markets_bounds()
    {
        var settings = new MarketPmSettings { BaasApiUrl = "http://localhost:5180", BaasApiKey = "k" };
        Assert.That(settings.Problems(), Is.Empty);
        Assert.That(settings.Rules, Is.EqualTo(new MarketRules(TimeSpan.FromSeconds(90), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(900), TimeSpan.FromSeconds(30))));
        settings.TickSeconds = 0;
        Assert.That(settings.Problems(), Is.EqualTo(new[] { "ProcessManager:TickSeconds must be at least 1" }));
    }
}
