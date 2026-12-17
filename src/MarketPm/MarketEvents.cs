using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Windlet.ProcessManagers.MarketPm;

/// <summary>What one of the market's events changes of what market-pm supervises.</summary>
public abstract record MarketChange
{
    public sealed record OrderQueued(BoardOrder Order) : MarketChange;
    public sealed record OrderPlaced(string Order, string NodeId, string Device, DateTime? At = null, long? DiskBytes = null) : MarketChange;
    public sealed record OrderStarted(string Order, DateTime At) : MarketChange;
    /// <summary>Its node failed it before it started: queued again as this attempt, never to be placed on that node again.</summary>
    public sealed record OrderRequeued(string Order, string NodeId, int Attempt, DateTime At) : MarketChange;
    public sealed record OrderStopping(string Order, DateTime Since) : MarketChange;
    /// <summary>The order is held to the node, by name, its account's store on a node's own disk is on.</summary>
    public sealed record OrderHeld(string Order, string Node) : MarketChange;
    public sealed record OrderEnded(string Order, bool ExpectsOutput = false) : MarketChange;
    public sealed record OutputSettled(string Order) : MarketChange;
    public sealed record NodeRegistered(string NodeId, string TenantId, string Name) : MarketChange;
    public sealed record NodeState(string NodeId, string State) : MarketChange;
    public sealed record NodeKey(string NodeId, bool Holds) : MarketChange;
    /// <summary>A node of the fleet starts onboarding: no key yet, nothing placed on it.</summary>
    public sealed record NodeOnboarding(string NodeId, string TenantId, string Name) : MarketChange;
    /// <summary>A node of the fleet moves on the market (onboarded, open, closed, retired); Holds, when its key came or went with it.</summary>
    public sealed record NodeStatus(string NodeId, string Status, bool? Holds) : MarketChange;
    /// <summary>A stream deleted (an account cleaned up): its order or node is gone.</summary>
    public sealed record Deleted(string? Order, string? NodeId) : MarketChange;
    /// <summary>The market told a node idle (Windlet.Ui#204): its stretch, since when.</summary>
    public sealed record NodeIdled(string NodeId, DateTime Since) : MarketChange;
    /// <summary>The market told a node's idle stretch ended: an order was placed on it.</summary>
    public sealed record NodeIdleEnded(string NodeId) : MarketChange;
    /// <summary>The accounts' component recorded what came of an idle stretch's email, sent or refused for good, for the last person owed it: nothing more is asked for it.</summary>
    public sealed record IdleMailSettled(string TenantId, string Node, DateTime Since) : MarketChange;
    /// <summary>The platform's market.idle_node_seconds set (Windlet.Ui#204): how long a node is free before it is told idle; 0, never.</summary>
    public sealed record IdleNotice(int Seconds) : MarketChange;
    /// <summary>The platform's market.queue_wait_seconds set (Windlet.Ui#278): how long an order waits for a node before it fails no-node-in-time.</summary>
    public sealed record QueueWait(int Seconds) : MarketChange;
}

/// <summary>
/// The market's events market-pm folds, a handler table keyed by event type; everything else is ignored. Each is read as
/// Windlet.Synchroniser reads it: the order or node is the metadata's <c>$correlationId</c> (else the stream's key), the account
/// its <c>tenant-id</c>, a time the event's own (else its <c>$applies</c>).
/// </summary>
public static class MarketEvents
{
    /// <summary>The Market's streams, the filter on the server.</summary>
    public const string StreamPrefix = "WindletMarket-";
    /// <summary>Where Windlet.Accounting records what came of an idle stretch's email: a workspace's people, or a person's own account.</summary>
    public static readonly string[] IdleMailStreams = ["WindletAccounting-Collaborating-", "WindletAccounting-ManagingAccount-"];

    /// <summary>The platform's settings stream, Windlet.Accounting's ConfiguringPlatform under the platform's id: a setting market-pm
    /// decides by (market.idle_node_seconds, Windlet.Ui#204), set there, is folded from the event itself, as a set, never by reading the board again.</summary>
    public static string SettingsStream(string platformTenantId) => $"WindletAccounting-ConfiguringPlatform-{platformTenantId}";

    public const string IdleNoticeSetting = "market.idle_node_seconds";
    public const string QueueWaitSetting = "market.queue_wait_seconds";

    /// <summary>
    /// A platform setting market-pm decides by, from its PlatformSettingSetV1: market.idle_node_seconds (Windlet.Ui#204) or market.queue_wait_seconds (Windlet.Ui#278), a string of digits. For market.idle_node_seconds one that is not is nothing, and what held holds; market.queue_wait_seconds takes the default instead, as the API reads it, as it does any value outside its bounds. Null for any other setting.
    /// </summary>
    private static MarketChange? Setting(ReadOnlySpan<byte> data)
    {
        try
        {
            using var body = JsonDocument.Parse(data.ToArray());
            if (body.RootElement.ValueKind != JsonValueKind.Object) return null;
            return Text(body.RootElement, "Name") switch
            {
                IdleNoticeSetting => int.TryParse(Text(body.RootElement, "Value"), NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
                    ? new MarketChange.IdleNotice(seconds)
                    : null,
                QueueWaitSetting => new MarketChange.QueueWait(MarketDecisions.QueueWait(int.TryParse(Text(body.RootElement, "Value"), NumberStyles.None, CultureInfo.InvariantCulture, out var wait) ? wait : null)),
                _ => null
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public const string OrderingPrefix = "WindletMarket-Ordering-";
    public const string HostingPrefix = "WindletMarket-Hosting-";
    /// <summary>The facts a node reports that end its order (windlet-node's), as the Synchroniser ends it on them.</summary>
    private static readonly HashSet<string> EndingFacts = new(StringComparer.Ordinal) { "JobFinished", "JobFailed", "JobStopped" };

    private delegate MarketChange? Handler(string id, string? tenant, JsonElement data, DateTime applies);

    private static readonly Dictionary<string, Handler> Handlers = new(StringComparer.Ordinal)
    {
        ["JobQueuedV1"] = Queued,
        ["JobQueuedV2"] = Queued,
        ["JobQueuedV3"] = Queued,
        ["JobQueuedV4"] = Queued,
        ["JobQueuedV6"] = Queued,
        ["JobQueuedV7"] = Queued,
        ["JobQueuedV8"] = Queued,
        ["JobQueuedV9"] = Queued,
        ["JobQueuedV10"] = Queued,
        ["JobQueuedV11"] = Queued,
        ["JobPlacedV1"] = Placed,
        ["JobPlacedV2"] = Placed,
        ["JobPlacedV3"] = Placed,
        ["OutputsStoredV1"] = (id, _, _, _) => new MarketChange.OutputSettled(id),
        ["OutputsStoredV2"] = (id, _, _, _) => new MarketChange.OutputSettled(id),
        ["OutputsStoredV3"] = (id, _, _, _) => new MarketChange.OutputSettled(id),
        ["OutputFailedV1"] = (id, _, _, _) => new MarketChange.OutputSettled(id),
        ["JobStoppingV1"] = (id, _, d, applies) => new MarketChange.OrderStopping(id, At(d, "AskedAt", applies)),
        ["JobHeldToNodeV1"] = (id, _, d, _) => Text(d, "Node") is { } node ? new MarketChange.OrderHeld(id, node) : null,
        ["JobRequeuedV1"] = (id, _, d, applies) => Text(d, "NodeId") is { } node && Int(d, "Attempt") is { } attempt
            ? new MarketChange.OrderRequeued(id, node, attempt, At(d, "RequeuedAt", applies))
            : null,
        ["JobFailedV1"] = (id, _, _, _) => new MarketChange.OrderEnded(id),
        ["JobStoppedV1"] = (id, _, _, _) => new MarketChange.OrderEnded(id, true),
        ["NodeFactReportedV1"] = (id, _, d, applies) => Text(d, "FactType") switch
        {
            "JobStarted" => new MarketChange.OrderStarted(id, At(d, "ReportedAt", applies)),
            "JobFinished" or "JobStopped" => new MarketChange.OrderEnded(id, true),
            "JobFailed" => new MarketChange.OrderEnded(id, OutputFollows(d)),
            { } fact when EndingFacts.Contains(fact) => new MarketChange.OrderEnded(id),
            _ => null
        },
        ["NodeRegisteredV1"] = (id, tenant, d, _) => Text(d, "Name") is { } name
            ? new MarketChange.NodeRegistered(id, tenant ?? Lower(Text(d, "TenantId")) ?? string.Empty, name)
            : null,
        ["NodeStateChangedV1"] = (id, _, d, _) => Text(d, "State") is { } state ? new MarketChange.NodeState(id, state) : null,
        ["NodeKeyReplacedV1"] = (id, _, _, _) => new MarketChange.NodeKey(id, true),
        ["NodeKeyRevokedV1"] = (id, _, _, _) => new MarketChange.NodeKey(id, false),
        ["NodeOnboardingStartedV1"] = (id, tenant, d, _) => Text(d, "Name") is { } name
            ? new MarketChange.NodeOnboarding(id, tenant ?? Lower(Text(d, "TenantId")) ?? string.Empty, name)
            : null,
        ["NodeOnboardedV1"] = (id, _, _, _) => new MarketChange.NodeStatus(id, "onboarded", true),
        ["NodeOpenedV1"] = (id, _, _, _) => new MarketChange.NodeStatus(id, "open", null),
        ["NodeClosedV1"] = (id, _, _, _) => new MarketChange.NodeStatus(id, "closed", null),
        ["NodeRetiredV1"] = (id, _, _, _) => new MarketChange.NodeStatus(id, "retired", false),
        ["NodeIdledV1"] = (id, _, d, applies) => new MarketChange.NodeIdled(id, At(d, "Since", At(d, "IdledAt", applies))),
        ["NodeIdleEndedV1"] = (id, _, _, _) => new MarketChange.NodeIdleEnded(id),
        // Windlet.Accounting's, on an account's or a workspace's stream, whose key is the account: the one thing market-pm reads of them.
        ["IdleNodeEmailedV1"] = MailSettled,
        ["IdleNodeEmailRejectedV1"] = MailSettled
    };

    /// <summary>An order taken, with its floors: the host memory one only when its size has one, the disk from the third version, the image's size on the fourth, that it lands on the eighth; the ninth and eleventh, an order by what it accepts (Windlet.Ui#141, an own card since Windlet.Ui#171), carry the floors of what it asked for as the others do. The node floors of the tenth and eleventh (Windlet.Ui#167) place nothing since Windlet.Ui#234.</summary>
    private static MarketChange Queued(string id, string? tenant, JsonElement d, DateTime applies) => new MarketChange.OrderQueued(new BoardOrder(
        id, tenant ?? Lower(Text(d, "TenantId")) ?? string.Empty, At(d, "QueuedAt", applies), Int(d, "DeadlineSeconds"), Long(d, "MemoryBytes") ?? 0,
        Text(d, "ComputeApi") ?? string.Empty, Text(d, "ComputeVersion"), null, null, null, null, Long(d, "HostMemoryBytes"), Long(d, "DiskBytes"), ImageBytes: Long(d, "ImageBytes"), Network: Text(d, "Network"), Port: Int(d, "Port"), Land: d.TryGetProperty("Land", out var land) && land.ValueKind == JsonValueKind.True,
        Accepted: d.TryGetProperty("Accepted", out var accepted) ? BoardOffer.Of(JsonNode.Parse(accepted.GetRawText())) : null));

    private static MarketChange? Placed(string id, string? tenant, JsonElement d, DateTime applies) =>
        Text(d, "NodeId") is { } node && Text(d, "Device") is { } device ? new MarketChange.OrderPlaced(id, node, device, At(d, "PlacedAt", applies), Long(d, "DiskBytes")) : null;

    private static MarketChange? MailSettled(string account, string? tenant, JsonElement d, DateTime applies) =>
        // One event a person: the stretch is settled by the one that says nobody still waits (StillOwed 0).
        Text(d, "Node") is { } node && Date(d, "Since") is { } since && (Int(d, "StillOwed") ?? 0) == 0 ? new MarketChange.IdleMailSettled(account.ToLowerInvariant(), node, since) : null;

    /// <summary>What an event changes, or null for one market-pm ignores or cannot read.</summary>
    public static MarketChange? Read(string eventType, string stream, ReadOnlySpan<byte> data, ReadOnlySpan<byte> metadata)
    {
        if (eventType == "$streamDeleted")
            return stream.StartsWith(OrderingPrefix, StringComparison.Ordinal) ? new MarketChange.Deleted(stream[OrderingPrefix.Length..], null)
                : stream.StartsWith(HostingPrefix, StringComparison.Ordinal) ? new MarketChange.Deleted(null, stream[HostingPrefix.Length..])
                : null;
        if (eventType == "PlatformSettingSetV1") return Setting(data);
        if (!Handlers.TryGetValue(eventType, out var handler)) return null;
        try
        {
            using var meta = metadata.IsEmpty ? null : JsonDocument.Parse(metadata.ToArray());
            using var body = JsonDocument.Parse(data.ToArray());
            var m = meta?.RootElement ?? default;
            var id = Text(m, "$correlationId") ?? Key(stream);
            if (id is null || body.RootElement.ValueKind != JsonValueKind.Object) return null;
            var applies = Date(m, "$applies") ?? DateTime.UtcNow;
            return handler(id, Lower(Text(m, "tenant-id")), body.RootElement, applies);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Key(string stream) =>
        stream.StartsWith(OrderingPrefix, StringComparison.Ordinal) ? stream[OrderingPrefix.Length..]
        : stream.StartsWith(HostingPrefix, StringComparison.Ordinal) ? stream[HostingPrefix.Length..]
        : null;

    private static string? Lower(string? value) => value?.Trim().ToLowerInvariant();

    /// <summary>The node says a failed job's output still comes: on the fact it told, as the market and the Synchroniser read it.</summary>
    private static bool OutputFollows(JsonElement data)
    {
        if (Text(data, "Fact") is not { } fact) return false;
        try
        {
            using var told = JsonDocument.Parse(fact);
            return told.RootElement.ValueKind == JsonValueKind.Object && told.RootElement.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.Object
                && d.TryGetProperty("output_follows", out var follows) && follows.ValueKind == JsonValueKind.True;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string? Text(JsonElement o, string name) =>
        o.ValueKind == JsonValueKind.Object && o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s ? s : null;

    private static int? Int(JsonElement o, string name) => o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : null;

    private static long? Long(JsonElement o, string name) => o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var l) ? l : null;

    private static DateTime? Date(JsonElement o, string name) =>
        Text(o, name) is { } s && DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var at)
            ? at
            : null;

    /// <summary>The event's own time when it names one, else when it applied.</summary>
    private static DateTime At(JsonElement o, string name, DateTime applies) => Date(o, name) is { } at && at > DateTime.UnixEpoch ? at : applies;
}

/// <summary>What the live subscription delivers: <see cref="Live"/> once it is confirmed, then each event as stored.</summary>
public abstract record MarketSignal
{
    public sealed record Live : MarketSignal;

    public sealed record Event(string Type, string Stream, byte[] Data, byte[] Metadata) : MarketSignal;
}

/// <summary>
/// A live subscription to the market's streams, from their end, with no checkpoint: what happened while it was not subscribed
/// is read off the board by the alignment that follows its confirmation. It ends, or throws, when the store drops it.
/// </summary>
public interface IMarketEvents
{
    IAsyncEnumerable<MarketSignal> SubscribeAsync(CancellationToken ct);
}

/// <summary>What the readings exchange delivers: <see cref="Live"/> once market-pm's queue is bound, then readings and the edge's pulses.</summary>
public abstract record ReadingSignal
{
    public sealed record Live : ReadingSignal;

    /// <summary>
    /// A node's readings as the edge took them: its devices verbatim, when, the host memory its jobs share, its free disk and the most
    /// an order's image may take on it (each null when it said none), and
    /// whether it is draining to upgrade itself and whether the edge holds it for a build below the contracts the platform serves
    /// (Windlet.Ui#34; each false when it said none).
    /// </summary>
    public sealed record Reading(string NodeId, JsonArray Devices, DateTime ReceivedAt, long? HostMemoryBytes = null, long? FreeDiskBytes = null,
        long? ImageBoundBytes = null, bool Draining = false, bool Held = false, bool JobNetwork = false, bool JobPort = false, bool JobLand = false) : ReadingSignal;

    /// <summary>The edge is up and takes readings.</summary>
    public sealed record Pulse(DateTime At) : ReadingSignal;

    public const string ReadingsType = "NodeReadings";
    public const string PulseType = "EdgePulse";

    /// <summary>
    /// A message of the readings exchange (Windlet.Api's <c>RabbitMqReadingsBus</c>), by its type: a reading
    /// <c>{ nodeId, devices, hostMemoryBytes?, receivedAt, ... }</c> or the edge's pulse <c>{ pulseAt }</c>; null for anything else.
    /// </summary>
    public static ReadingSignal? Read(string? type, ReadOnlySpan<byte> body)
    {
        try
        {
            if (JsonNode.Parse(body.ToArray()) is not JsonObject o) return null;
            if (type == PulseType)
                return Time(o, "pulseAt") is { } at ? new Pulse(at) : null;
            if (type is null or ReadingsType)
                return Board.Text(o, "nodeId") is { } node && o["devices"] is JsonArray devices && Time(o, "receivedAt") is { } received
                    ? new Reading(node, (JsonArray)devices.DeepClone(), received,
                        o["hostMemoryBytes"] is JsonValue host && host.TryGetValue<long>(out var bytes) ? bytes : null,
                        o["freeDiskBytes"] is JsonValue free && free.TryGetValue<long>(out var disk) ? disk : null,
                        o["imageBoundBytes"] is JsonValue image && image.TryGetValue<long>(out var bound) ? bound : null,
                        o["draining"] is JsonValue drains && drains.TryGetValue<bool>(out var draining) && draining,
                        o["held"] is JsonValue holds && holds.TryGetValue<bool>(out var held) && held,
                        o["jobNetwork"] is JsonValue offers && offers.TryGetValue<bool>(out var jobNetwork) && jobNetwork,
                        o["jobPort"] is JsonValue ports && ports.TryGetValue<bool>(out var jobPort) && jobPort,
                        o["jobLand"] is JsonValue lands && lands.TryGetValue<bool>(out var jobLand) && jobLand)
                    : null;
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static DateTime? Time(JsonObject o, string name) =>
        Board.Text(o, name) is { } s && DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var at)
            ? at
            : null;
}

/// <summary>
/// A live queue of market-pm's own on the readings exchange (fan-out), deleted when it disconnects: a reading sent while it
/// was not there is gone, and the node's next one says the same. It ends, or throws, when the broker drops it.
/// </summary>
public interface IReadings
{
    IAsyncEnumerable<ReadingSignal> SubscribeAsync(CancellationToken ct);
}
