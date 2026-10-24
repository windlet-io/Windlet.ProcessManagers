namespace Windlet.ProcessManagers.MarketPm;

/// <summary>
/// The market's events market-pm reacts to: a handler table keyed by event type, everything else ignored. An event is only the
/// signal of WHEN to look again; what is decided is read off the board, never off the event.
/// </summary>
public static class MarketEvents
{
    /// <summary>The Market's streams (WindletMarket-Ordering-&lt;order&gt;, WindletMarket-Hosting-&lt;node&gt;), the filter on the server.</summary>
    public const string StreamPrefix = "WindletMarket-";

    private static readonly Dictionary<string, string> Handlers = new(StringComparer.Ordinal)
    {
        ["JobQueuedV1"] = "an order to place",
        ["JobFailedV1"] = "an order ended: its device is free",
        ["JobStoppedV1"] = "an order ended: its device is free",
        ["NodeFactReportedV1"] = "a node's fact: it may end an order",
        ["NodeStateChangedV1"] = "a node up or lost",
        ["NodeRegisteredV1"] = "a node that holds a key",
        ["NodeKeyReplacedV1"] = "a node that holds a key",
        ["NodeKeyRevokedV1"] = "a node that no longer holds a key"
    };

    /// <summary>Why an event of this type makes market-pm look again, or null for one it ignores.</summary>
    public static string? Why(string eventType) => Handlers.GetValueOrDefault(eventType);
}

/// <summary>What the live subscription delivers: <see cref="Live"/> once it is confirmed, then each event's type and stream.</summary>
public abstract record MarketSignal
{
    public sealed record Live : MarketSignal;

    public sealed record Event(string Type, string Stream) : MarketSignal;
}

/// <summary>
/// A live subscription to the market's streams, from their end, with no checkpoint: what happened while it was not subscribed
/// is read off the board by the tick that follows. It ends, or throws, when the store drops it.
/// </summary>
public interface IMarketEvents
{
    IAsyncEnumerable<MarketSignal> SubscribeAsync(CancellationToken ct);
}
