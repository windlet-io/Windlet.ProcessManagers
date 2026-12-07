using System.Runtime.CompilerServices;
using KurrentDB.Client;

namespace Windlet.ProcessManagers.MarketPm;

/// <summary>
/// <see cref="IMarketEvents"/> on KurrentDB: <c>SubscribeToAll(FromAll.End)</c> filtered on the server to the market's streams,
/// as Sudio's process managers subscribe, and to the platform's settings stream, whose market.idle_node_seconds it tells idle nodes by (Windlet.Ui#204).
/// </summary>
public sealed class KurrentMarketEvents(KurrentDBClient store, MarketPmSettings settings) : IMarketEvents
{
    public static KurrentDBClient Connect(string link)
    {
        var settings = KurrentDBClientSettings.Create(link);
        settings.ConnectionName = "windlet-market-pm";
        // A filtered $all subscription idles for hours on a quiet market. Without HTTP/2 keepalive pings the server reaps the
        // stream and no event arrives again.
        settings.CreateHttpMessageHandler = () => new SocketsHttpHandler
        {
            KeepAlivePingDelay = TimeSpan.FromSeconds(10),
            KeepAlivePingTimeout = TimeSpan.FromSeconds(10),
            KeepAlivePingPolicy = HttpKeepAlivePingPolicy.Always,
            PooledConnectionIdleTimeout = Timeout.InfiniteTimeSpan,
            EnableMultipleHttp2Connections = true
        };
        return new KurrentDBClient(settings);
    }

    public async IAsyncEnumerable<MarketSignal> SubscribeAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var filter = new SubscriptionFilterOptions(StreamFilter.Prefix([MarketEvents.StreamPrefix, MarketEvents.SettingsStream(settings.PlatformTenantId), .. MarketEvents.IdleMailStreams]));
        await using var subscription = store.SubscribeToAll(FromAll.End, filterOptions: filter, cancellationToken: ct);
        await foreach (var message in subscription.Messages.WithCancellation(ct))
        {
            if (message is StreamMessage.SubscriptionConfirmation)
                yield return new MarketSignal.Live();
            else if (message is StreamMessage.Event(var resolved))
                yield return new MarketSignal.Event(resolved.Event.EventType, resolved.Event.EventStreamId, resolved.Event.Data.ToArray(), resolved.Event.Metadata.ToArray());
        }
    }
}
