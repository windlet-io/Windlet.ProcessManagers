using System.Text.Json.Nodes;

namespace Windlet.ProcessManagers.MarketPm;

/// <summary>What placement reads of a node's reported device (best-peer's get-hardware-state shape).</summary>
public static class Fit
{
    public static string? Id(JsonObject device) => Board.Text(device, "id");

    public static long TotalMemory(JsonObject device) =>
        device["memory"] is JsonObject m && m["total_bytes"] is JsonValue t && t.TryGetValue<long>(out var bytes) ? bytes : 0;

    public static bool IsBusy(JsonObject device) => device["availability"] is JsonObject a && Board.Text(a, "state") == "busy";

    /// <summary>
    /// What a node whose readings name no host memory is taken to give each job: small's floor, uncounted. A node built before it
    /// reported its host memory gives every job its own ceiling, half its host's by default, so it takes small orders as it did
    /// before the floors, until nodes upgrade themselves (behavioralstate/spec#134).
    /// </summary>
    public const long SilentNodeHostMemoryBytes = 16L * 1024 * 1024 * 1024;

    /// <summary>
    /// Whether a node gives an order the host memory its size promises: always for an order with no host floor; for one with a
    /// floor, when the node's readings said how much host memory its jobs share and that, less what its other orders hold (their
    /// floors), is the floor or more, or when they said none and the floor is <see cref="SilentNodeHostMemoryBytes"/> at most.
    /// </summary>
    public static bool GivesHostMemory(BoardNode node, long? hostMemoryBytes, long held = 0) =>
        hostMemoryBytes is not > 0
        || (node.HostMemoryBytes is { } pool ? pool - held >= hostMemoryBytes : hostMemoryBytes <= SilentNodeHostMemoryBytes);

    /// <summary>
    /// Whether a device meets the floors a device is held to: its memory, and the compute API at the order's version or newer. The
    /// host memory is the node's, checked by <see cref="GivesHostMemory"/>; the disk is not in the readings, so it is not checked.
    /// </summary>
    public static bool Meets(JsonObject device, long memoryBytes, string computeApi, string? computeVersion)
    {
        if (TotalMemory(device) < memoryBytes) return false;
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
