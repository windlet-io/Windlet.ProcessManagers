using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Windlet.ProcessManagers.MarketPm;

/// <summary>
/// The email owed for an idle stretch (spec#333): the stretch, until when it is worth asking, and when it is asked next (null: now). It is
/// asked of the accounts' component until that component records what came of it, since a mail provider that decided nothing records nothing.
/// </summary>
public sealed record IdleMail(DateTime Since, DateTime Until, DateTime? NextAt = null)
{
    /// <summary>How long after the API took the command it is asked again, with nothing recorded meanwhile.</summary>
    public static readonly TimeSpan Again = TimeSpan.FromMinutes(10);
    /// <summary>How long after the stretch was heard told its email is still asked for.</summary>
    public static readonly TimeSpan For = TimeSpan.FromHours(2);

    public bool Due(DateTime now) => now < Until && (NextAt is null || now >= NextAt);
}

/// <summary>
/// One offer an order by an offer or a filter accepts (behavioralstate/spec#252, #253): its id, its price per second as the order was
/// queued, and the device names its cards were matched by then. A card is of the offer when the name it reports is one of them, ignoring
/// case and the spaces around it.
/// </summary>
public sealed record BoardOffer(string Offer, decimal PricePerSecond, IReadOnlyList<string> DeviceNames)
{
    /// <summary>
    /// The offer an order by its account's own card is taken with (spec#291, the private fleet; Windlet.Api's Placement.OwnOffer): a card its own
    /// nodes report, at no price. No menu offer is named so, and an order that accepts it goes only to a node of its own account.
    /// </summary>
    public const string Own = "own";

    public bool Names(string? deviceName) =>
        deviceName?.Trim() is { Length: > 0 } name && DeviceNames.Any(d => string.Equals(d.Trim(), name, StringComparison.OrdinalIgnoreCase));

    /// <summary>The offers as get-market-board serves them (snake_case) or as JobQueuedV9 records them (PascalCase); null when there are none.</summary>
    public static IReadOnlyList<BoardOffer>? Of(JsonNode? accepted)
    {
        if (accepted is not JsonArray { Count: > 0 } list) return null;
        var offers = new List<BoardOffer>();
        foreach (var a in list.OfType<JsonObject>())
        {
            var offer = Board.Text(a, "offer") ?? Board.Text(a, "Offer");
            var price = (a["price_per_second"] ?? a["PricePerSecond"]) is JsonValue p && p.TryGetValue<decimal>(out var d) ? d : (decimal?)null;
            var names = (a["device_names"] ?? a["DeviceNames"]) is JsonArray n ? n.OfType<JsonValue>().Select(v => v.TryGetValue<string>(out var s) ? s : null).OfType<string>().ToList() : [];
            if (offer is not null && price is { } at) offers.Add(new BoardOffer(offer, at, names));
        }
        return offers.Count == 0 ? null : offers;
    }
}

/// <summary>
/// A live order as get-market-board serves it: its account, its floors (the host memory one only when its size has one), where it
/// is placed and since when it runs or is asked to stop; once a node failed it before it started, its attempt, when it was queued
/// again and the nodes that failed it (null when none), never placed on again; its image's layers as the platform's registry holds
/// them (null for an image elsewhere), never placed on a node whose image bound is under it.
/// </summary>
public sealed record BoardOrder(
    string Order, string TenantId, DateTime QueuedAt, int? DeadlineSeconds, long MemoryBytes, string ComputeApi, string? ComputeVersion,
    string? NodeId, string? Device, DateTime? StartedAt, DateTime? StoppingSince, long? HostMemoryBytes = null, long? DiskBytes = null, DateTime? PlacedAt = null,
    int Attempt = 1, DateTime? RequeuedAt = null, IReadOnlySet<string>? TriedNodes = null, long? ImageBytes = null, string? Network = null, int? Port = null, bool Land = false,
    IReadOnlyList<BoardOffer>? Accepted = null, long? ImageRoomFloorBytes = null, long? DownloadFloorBytesPerSecond = null)
{
    public bool Placed => NodeId is not null;
    /// <summary>Since when it waits for a node: queued, or queued again after its node failed it.</summary>
    public DateTime WaitingSince => RequeuedAt ?? QueuedAt;
    public bool Tried(string nodeId) => TriedNodes?.Contains(nodeId) == true;
    /// <summary>Whether it was taken by its account's own card (<see cref="BoardOffer.Own"/>), so only a node of its own account takes it.</summary>
    public bool ByOwnCard => Accepted?.Any(a => string.Equals(a.Offer, BoardOffer.Own, StringComparison.Ordinal)) == true;
}

/// <summary>
/// A node as get-market-board serves it: its state, whether it holds a key, when it was last heard, its latest devices (best-peer's
/// get-hardware-state), the host memory its latest readings say its jobs share (null when they said none), its status on the
/// market (onboarding, onboarded, open, closed, retired; null for a node registered on an account), its free disk and the most an
/// order's image may take on it, the room for images on its engine's disk and the speed its link measured (each null when its readings said none), whether it offers an order a network, whether it offers one a port, whether it is draining to upgrade itself, and whether the edge holds it for a build
/// below the contracts the platform serves (spec#134: nothing is placed on either). <c>IdleSince</c> is the idle stretch the market has told and
/// not ended (spec#333; the board's <c>idle_since</c>, <c>NodeIdledV1</c>'s <c>Since</c>), null when it is not idle. <c>FreeSince</c> is market-pm's own
/// process state, never on the wire: since when it has had nothing placed on it, as market-pm itself saw (<see cref="MarketState"/>); <c>OrderLeftAt</c>,
/// its own too, is when it last saw an order leave the node, which a start or a gap in the subscription never moves; and <c>Mail</c>,
/// its own as well, is the idle stretch it heard the market tell and whose email is not recorded yet (<c>send-idle-node-email</c>), with
/// <c>MailDoneSince</c> the last stretch whose email is settled, so the same stretch heard again owes nothing.
/// </summary>
public sealed record BoardNode(string NodeId, string TenantId, string Name, string State, bool HoldsKey, DateTime? HeardAt, JsonArray Devices, long? HostMemoryBytes = null,
    string? Status = null, long? FreeDiskBytes = null, long? ImageBoundBytes = null, bool Draining = false, bool Held = false, bool JobNetwork = false, bool JobPort = false, bool JobLand = false,
    long? ImageRoomBytes = null, long? DownloadBytesPerSecond = null, DateTime? IdleSince = null, DateTime? FreeSince = null, DateTime? OrderLeftAt = null, IdleMail? Mail = null, DateTime? MailDoneSince = null)
{
    public const string Up = "up";
    public const string Open = "open";
    public const string Closed = "closed";
    public const string Retired = "retired";
    public bool IsUp => State == Up;
    /// <summary>Whether orders are placed on it: a node of the fleet once opened, a node registered on an account until it is closed.</summary>
    public bool OnMarket => Status is null or Open;
}

/// <summary>
/// Whether the readings reach market-pm: when the edge last pulsed on the readings exchange, and whether market-pm's queue on it
/// is live (on get-market-board, the telemetry's own pulse and whether it had read every reading by then).
/// </summary>
public sealed record TelemetryPulse(DateTime? PulseAt, bool CaughtUp);

/// <summary>What market-pm reads when it aligns (Windlet.Api's get-market-board), and what it decides on: every live order, oldest first, every node and the pulse.</summary>
public sealed record BoardOutput(string Order, string TenantId, DateTime EndedAt, string? NodeId, long? DiskBytes);

public sealed record Board(IReadOnlyList<BoardOrder> Orders, IReadOnlyList<BoardNode> Nodes, TelemetryPulse Telemetry, IReadOnlyList<BoardOutput>? Outputs = null,
    int? InputSeconds = null, int? OutputSeconds = null, bool OwnNodesOnly = false, int? IdleNoticeSeconds = null)
{
    /// <summary>
    /// Whether a free node is told idle at all (spec#333): the platform's market.idle_node_seconds, the board's
    /// <c>settings.market_idle_node_seconds</c>, is how long a node is free before it is told; null or 0 is off, and nothing is ever told idle.
    /// </summary>
    public bool TellsIdle => IdleNoticeSeconds is > 0;

    /// <summary>The board, or null with the reason when the answer is not one: nothing is decided on half a board.</summary>
    public static Board? Parse(string json, out string? why)
    {
        try
        {
            if (JsonNode.Parse(json) is not JsonObject root || root["orders"] is not JsonArray orders || root["nodes"] is not JsonArray nodes
                || root["telemetry"] is not JsonObject telemetry)
            {
                why = "orders, nodes or telemetry is missing";
                return null;
            }
            var board = new Board(
                orders.Select(o => ToOrder(o as JsonObject ?? throw new FormatException("an order is not an object"))).ToList(),
                nodes.Select(n => ToNode(n as JsonObject ?? throw new FormatException("a node is not an object"))).ToList(),
                new TelemetryPulse(Date(telemetry, "pulse_at"), Value<bool>(telemetry, "caught_up") ?? false),
                root["outputs"] is JsonArray outputs ? outputs.Select(o => ToOutput(o as JsonObject ?? throw new FormatException("an output is not an object"))).ToList() : null,
                root["settings"] is JsonObject settings ? Value<int>(settings, "storage_input_seconds") : null,
                root["settings"] is JsonObject waits ? Value<int>(waits, "storage_output_seconds") : null,
                root["settings"] is JsonObject own && (Value<bool>(own, "market_own_nodes_only") ?? false),
                root["settings"] is JsonObject idle ? Value<int>(idle, "market_idle_node_seconds") : null);
            why = null;
            return board;
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException)
        {
            why = ex.Message;
            return null;
        }
    }

    private static BoardOrder ToOrder(JsonObject o) => new(
        Required(o, "order"), Required(o, "tenant_id"), Date(o, "queued_at") ?? throw new FormatException("an order has no queued_at"),
        Value<int>(o, "deadline_seconds"), Value<long>(o, "memory_bytes") ?? 0, Text(o, "compute_api") ?? string.Empty, Text(o, "compute_version"),
        Text(o, "node_id"), Text(o, "device"), Date(o, "started_at"), Date(o, "stopping_since"), Value<long>(o, "host_memory_bytes"), Value<long>(o, "disk_bytes"), Date(o, "placed_at"),
        Value<int>(o, "attempt") ?? 1, Date(o, "requeued_at"), Tried(o["tried_nodes"]), Value<long>(o, "image_bytes"), Text(o, "network"), Value<int>(o, "port"), Value<bool>(o, "land") ?? false,
        BoardOffer.Of(o["accepted"]), Value<long>(o, "image_room_floor_bytes"), Value<long>(o, "download_floor_bytes_per_second"));

    private static IReadOnlySet<string>? Tried(JsonNode? nodes) =>
        nodes is JsonArray { Count: > 0 } ids ? ids.OfType<JsonValue>().Select(v => v.TryGetValue<string>(out var id) ? id : null).OfType<string>().ToHashSet(StringComparer.Ordinal) : null;

    private static BoardOutput ToOutput(JsonObject o) => new(
        Required(o, "order"), Required(o, "tenant_id"), Date(o, "ended_at") ?? throw new FormatException("an output has no ended_at"), Text(o, "node_id"), Value<long>(o, "disk_bytes"));

    private static BoardNode ToNode(JsonObject n) => new(
        Required(n, "node_id"), Required(n, "tenant_id"), Required(n, "name"), Text(n, "state") ?? string.Empty, Value<bool>(n, "holds_key") ?? false,
        Date(n, "heard_at"), n["devices"] is JsonArray devices ? (JsonArray)devices.DeepClone() : [], Value<long>(n, "host_memory_bytes"), Text(n, "status"),
        Value<long>(n, "free_disk_bytes"), Value<long>(n, "image_bound_bytes"), Value<bool>(n, "draining") ?? false,
        Value<bool>(n, "held") ?? false, Value<bool>(n, "job_network") ?? false, Value<bool>(n, "job_port") ?? false, Value<bool>(n, "job_land") ?? false,
        Value<long>(n, "image_room_bytes"), Value<long>(n, "download_bytes_per_second"), Date(n, "idle_since"));

    internal static string? Text(JsonObject o, string name) => o[name] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;

    private static string Required(JsonObject o, string name) => Text(o, name) ?? throw new FormatException($"'{name}' is missing");

    private static T? Value<T>(JsonObject o, string name) where T : struct => o[name] is JsonValue v && v.TryGetValue<T>(out var t) ? t : null;

    private static DateTime? Date(JsonObject o, string name) =>
        Text(o, name) is { } s
            ? DateTime.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal)
            : null;
}
