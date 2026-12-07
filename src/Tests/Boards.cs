using System.Text.Json.Nodes;
using Windlet.ProcessManagers.MarketPm;

namespace Tests;

/// <summary>Boards made to measure, in the shapes get-market-board serves.</summary>
internal static class Boards
{
    public static readonly DateTime Now = new(2026, 10, 24, 8, 0, 0, DateTimeKind.Utc);
    public static readonly MarketRules Rules = new(TimeSpan.FromSeconds(90), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(900), TimeSpan.FromSeconds(30));
    public const long Gb = 1024L * 1024 * 1024;

    /// <summary>Since when the telemetry has been current, long enough to trust a node's silence.</summary>
    public static readonly DateTime? Trusted = Now.AddMinutes(-10);

    public static JsonObject Device(string id = "gpu-0", long memory = 24 * Gb, string api = "cuda", string version = "12.4", bool busy = false, string name = "a device") => new()
    {
        ["id"] = id,
        ["name"] = name,
        ["memory"] = new JsonObject { ["total_bytes"] = memory },
        ["compute"] = new JsonArray(new JsonObject { ["api"] = api, ["version"] = version }),
        ["availability"] = new JsonObject { ["state"] = busy ? "busy" : "free" }
    };

    public static BoardNode Node(string id = "n-1", string state = "up", bool key = true, DateTime? heard = null, long? hostMemory = null, params JsonObject[] devices) =>
        new(id, "operator", $"lab-{id}", state, key, heard ?? Now.AddSeconds(-5), devices.Length > 0 ? new JsonArray(devices.Select(d => (JsonNode)d).ToArray()) : new JsonArray(Device()), hostMemory);

    /// <summary>A node of the fleet, up with one free device, at this status on the market.</summary>
    public static BoardNode FleetNode(string status, string id = "n-1") => Node(id) with { TenantId = "fleet-001", Status = status };

    /// <summary>An order of the nodes' own account, by its own card: <see cref="Device"/>'s default name (Windlet.Ui#171).</summary>
    public static BoardOrder Queued(string id = "o-1", DateTime? queued = null, int? deadline = null, long memory = 8 * Gb, string api = "cuda", string? version = null, long? hostMemory = null) =>
        new(id, "operator", queued ?? Now.AddSeconds(-10), deadline, memory, api, version, null, null, null, null, hostMemory, Accepted: [new BoardOffer(BoardOffer.Own, ["a device"])]);

    public static BoardOrder Placed(string id = "o-1", string node = "n-1", string device = "gpu-0", DateTime? started = null, int? deadline = null, DateTime? stopping = null, long? hostMemory = null) =>
        new(id, "buyer", Now.AddMinutes(-5), deadline, 8 * Gb, "cuda", null, node, device, started, stopping, hostMemory);

    public static Board Of(IEnumerable<BoardOrder>? orders = null, IEnumerable<BoardNode>? nodes = null, TelemetryPulse? pulse = null) =>
        new((orders ?? []).ToList(), (nodes ?? []).ToList(), pulse ?? new TelemetryPulse(Now.AddSeconds(-5), true));

    public static IReadOnlyList<MarketCommand> Decide(Board board, DateTime? trustedSince = null, IReadOnlyCollection<Placement>? inFlight = null) =>
        MarketDecisions.Decide(board, Now, trustedSince ?? Trusted, inFlight ?? [], Rules);

    /// <summary>get-market-board's answer: order o-1 queued for 8 GB of CUDA by its account's own card (or none), and node n-1 of that account up with one free device, heard when said, at its status on the market when given.</summary>
    public static string BoardJson(bool order = true, string heard = "2026-10-24T07:59:55Z", bool node = true, string? status = null) => new JsonObject
    {
        ["orders"] = order
            ? new JsonArray(new JsonObject
            {
                ["order"] = "o-1", ["tenant_id"] = "operator", ["queued_at"] = "2026-10-24T07:59:50Z", ["memory_bytes"] = 8 * Gb, ["compute_api"] = "cuda",
                ["accepted"] = new JsonArray(new JsonObject { ["offer"] = BoardOffer.Own, ["device_names"] = new JsonArray("a device") })
            })
            : new JsonArray(),
        ["nodes"] = node
            ? new JsonArray(new JsonObject
            {
                ["node_id"] = "n-1", ["tenant_id"] = "operator", ["name"] = "lab-a", ["state"] = "up", ["holds_key"] = true,
                ["heard_at"] = heard, ["devices"] = new JsonArray(Device()), ["status"] = status
            })
            : new JsonArray(),
        ["telemetry"] = new JsonObject { ["pulse_at"] = "2026-10-24T07:59:58Z", ["caught_up"] = true }
    }.ToJsonString();
}
