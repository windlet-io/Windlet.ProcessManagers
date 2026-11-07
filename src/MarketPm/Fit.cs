using System.Text.Json.Nodes;

namespace Windlet.ProcessManagers.MarketPm;

/// <summary>What placement reads of a node's reported device (best-peer's get-hardware-state shape).</summary>
public static class Fit
{
    public static string? Id(JsonObject device) => Board.Text(device, "id");

    /// <summary>The device's name as the node reports it (Windlet.Node's readings), which an offer's device names match (spec#253).</summary>
    public static string? Name(JsonObject device) => Board.Text(device, "name");

    public static long TotalMemory(JsonObject device) =>
        device["memory"] is JsonObject m && m["total_bytes"] is JsonValue t && t.TryGetValue<long>(out var bytes) ? bytes : 0;

    public static bool IsBusy(JsonObject device) => device["availability"] is JsonObject a && Board.Text(a, "state") == "busy";

    /// <summary>
    /// Whether a node gives an order the host memory its size promises: always for an order with no host floor; for one with a
    /// floor, when the node's readings said how much host memory its jobs share and that, less what its other orders hold (their
    /// floors), is the floor or more. A node that said none gives none: a build from before it said, which the edge holds anyway
    /// (spec#134). The same as Windlet.Api's Placement.
    /// </summary>
    public static bool GivesHostMemory(BoardNode node, long? hostMemoryBytes, long held = 0) =>
        hostMemoryBytes is not > 0 || node.HostMemoryBytes is { } pool && pool - held >= hostMemoryBytes;

    /// <summary>
    /// Whether a node pulls an order's image (spec#163): one that said no image bound pulls any; one that did, an image whose layers, as
    /// the platform's registry holds them, are not larger. An order whose image is elsewhere is not sized and goes anywhere; the node
    /// still gives up a pull that grows past its bound. The same as Windlet.Api's Placement, which refuses at run-job an image no node takes.
    /// </summary>
    public static bool HoldsImage(BoardNode node, long? imageBytes) => imageBytes is not > 0 || node.ImageBoundBytes is not { } bound || bound >= imageBytes;

    /// <summary>
    /// Whether a node gives an order the network it asked for (spec#211): any node for an order that asked for none; for one that did, only
    /// a node whose readings said it offers one. A node that said nothing offers nothing. The same as Windlet.Api's Placement.
    /// </summary>
    public static bool GivesNetwork(BoardNode node, string? network) => network is null || node.JobNetwork;

    /// <summary>
    /// Whether a node gives an order the port it asked for (spec#211): any node for an order that asked for none; for one that did, only a
    /// node whose readings said it offers ports, which it says while it holds its tunnel to the gateway. A node that said nothing offers none.
    /// The same as Windlet.Api's Placement.
    /// </summary>
    public static bool GivesPort(BoardNode node, int? port) => port is null || node.JobPort;

    /// <summary>Whether a node gives an order the landing it asked for (spec#218): any node for an order that did not ask; for one that did, only a node whose readings say it does.</summary>
    public static bool GivesLand(BoardNode node, bool land) => !land || node.JobLand;

    /// <summary>
    /// Whether a node pulls an image of an order's image room floor (behavioralstate/spec#287): always for an order with none; else when
    /// the lower of its image bound and the room on its engine's disk is the floor or more. A node that said neither meets it not. While an
    /// order runs on it (<paramref name="running"/>), its image is not in the room it says, so the floor holds as it was. The same as
    /// Windlet.Api's Placement, which offers the size.
    /// </summary>
    public static bool HasImageRoom(BoardNode node, long? floorBytes, bool running = false) =>
        floorBytes is not > 0 || running || ImageMost(node) is { } most && most >= floorBytes;

    /// <summary>The most image a node pulls: the lower of its bound and its room, either when it said one; null when it said neither.</summary>
    public static long? ImageMost(BoardNode node) => (node.ImageBoundBytes, node.ImageRoomBytes) switch
    {
        ({ } bound, { } room) => Math.Min(bound, room),
        ({ } bound, null) => bound,
        (null, { } room) => room,
        _ => null
    };

    /// <summary>Whether a node's link meets an order's link floor (spec#287): always for an order with none; else when the speed it measured is the floor or more. A node that measured none meets it not.</summary>
    public static bool HasLink(BoardNode node, long? floorBytesPerSecond) =>
        floorBytesPerSecond is not > 0 || node.DownloadBytesPerSecond is { } rate && rate >= floorBytesPerSecond;

    public static bool HasDisk(BoardNode node, long? diskBytes, long held = 0) =>
        diskBytes is not > 0 || node.FreeDiskBytes is not { } free || free - held >= diskBytes;

    /// <summary>
    /// How far short of an order's device memory floor a device may report and still meet it, in percent: what the driver and the
    /// system reserve never keeps a card from its size (a 32 GB card reports 31.84 GiB, an 80 GB one 79 GiB; behavioralstate/spec#153),
    /// and the menu keeps its round numbers. The same as Windlet.Api's Placement, which answers get-menu.
    /// </summary>
    public const int MemoryTolerancePercent = 3;

    /// <summary>Whether a device's memory meets a floor: the floor less <see cref="MemoryTolerancePercent"/> or more.</summary>
    public static bool MeetsMemory(long totalBytes, long floorBytes) => totalBytes * 100 >= floorBytes * (100 - MemoryTolerancePercent);

    /// <summary>
    /// Whether a device meets the floors a device is held to: its memory (<see cref="MeetsMemory"/>), and the compute API at the order's
    /// version or newer. The host memory is the node's, checked by <see cref="GivesHostMemory"/>; the disk is the node's free disk, checked by <see cref="HasDisk"/>.
    /// </summary>
    public static bool Meets(JsonObject device, long memoryBytes, string computeApi, string? computeVersion)
    {
        if (!MeetsMemory(TotalMemory(device), memoryBytes)) return false;
        if (device["compute"] is not JsonArray apis) return false;
        return apis.OfType<JsonObject>().Any(c =>
            string.Equals(Board.Text(c, "api"), computeApi, StringComparison.OrdinalIgnoreCase)
            && VersionAtLeast(Board.Text(c, "version"), computeVersion));
    }

    /// <summary>Dotted numbers compared part by part: 13.0 is at least 12.8, 12 is not; an order that names no version takes any; a device that names none meets only that.</summary>
    public static bool VersionAtLeast(string? offered, string? wanted)
    {
        if (string.IsNullOrWhiteSpace(wanted)) return true;
        if (string.IsNullOrWhiteSpace(offered)) return false;
        var have = offered.Split('.').Select(p => int.TryParse(p, out var n) ? n : -1).ToArray();
        var need = wanted.Split('.').Select(p => int.TryParse(p, out var n) ? n : -1).ToArray();
        if (have.Any(n => n < 0) || need.Any(n => n < 0)) return false;
        for (var i = 0; i < Math.Max(have.Length, need.Length); i++)
        {
            var h = i < have.Length ? have[i] : 0;
            var n = i < need.Length ? need[i] : 0;
            if (h != n) return h > n;
        }
        return true;
    }
}
