using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace Windlet.ProcessManagers.MarketPm;

/// <summary>One run to draw cash for: the account it ran for, the order, what the market metered it at, in whole millionths, its currency and when it ended.</summary>
public sealed record RunToDraw(string AccountId, string OrderId, long Amount, string Currency, DateTime EndedAt) : IDue
{
    public const string Compute = "compute";

    string IDue.Id => OrderId;
    string IDue.Owner => AccountId;
    DateTime? IDue.ExpiresAt => null;

    /// <summary>The one command it takes, its id the order, on the account's route: a second send draws nothing more.</summary>
    public MarketCommand Command => new("draw-cash", "DrawCash", AccountId, DeterministicId.V5($"draw-cash:{OrderId}"),
        new JsonObject
        {
            ["TenantId"] = AccountId, ["Ref"] = OrderId, ["Kind"] = Compute, ["Amount"] = Amount, ["Currency"] = Currency,
            ["At"] = EndedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)
        }, "an order that ended draws what it was billed");
}

/// <summary>
/// The events funding-pm reads: the market's RunMeteredV1 on an order's stream, the account its metadata's tenant-id, and Accounting's CashDrawnV1
/// on the account's Funding stream. A run metered at nothing (its node ended it after its start, or it never started) waits for no draw.
/// </summary>
public static class FundingEvents
{
    public const string OrderingPrefix = "WindletMarket-Ordering-";
    public const string FundingPrefix = "WindletAccounting-Funding-";
    private const string MeteredEvent = "RunMeteredV1";
    private const string DrawnEvent = "CashDrawnV1";

    /// <summary>What an event changes, or null for any other event or one that does not name what it changes.</summary>
    public static DueChange? Read(string eventType, ReadOnlyMemory<byte> data, ReadOnlyMemory<byte> metadata)
    {
        if (eventType is not (MeteredEvent or DrawnEvent)) return null;
        try
        {
            using var body = JsonDocument.Parse(data);
            if (eventType == DrawnEvent)
                return Text(body.RootElement, "Kind") == RunToDraw.Compute && Text(body.RootElement, "Ref") is { } drawn ? new DueChange.Settled(drawn) : null;
            using var meta = JsonDocument.Parse(metadata);
            if (Text(meta.RootElement, "$correlationId") is not { } order || Text(meta.RootElement, "tenant-id") is not { } account) return null;
            if (!body.RootElement.TryGetProperty("AmountMillionths", out var amount) || !amount.TryGetInt64(out var millionths) || millionths <= 0) return null;
            if (Text(body.RootElement, "Currency") is not { } currency) return null;
            if (!DateTime.TryParse(Text(body.RootElement, "EndedAt"), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var ended)) return null;
            return new DueChange.Asked(new RunToDraw(account, order, millionths, currency, ended));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString()) ? value.GetString() : null;
}

/// <summary>The live subscription to the orders' and the accounts' Funding streams, behind what the code owns: the tests raise its signals.</summary>
public interface IFundingEvents : IDueEvents;

/// <summary><see cref="IFundingEvents"/> on KurrentDB, one subscription filtered on both prefixes.</summary>
public sealed class KurrentFundingEvents(KurrentDB.Client.KurrentDBClient store) : KurrentDueEvents(store, FundingEvents.OrderingPrefix, FundingEvents.FundingPrefix), IFundingEvents;

/// <summary>
/// Every order that ended billed more than nothing draws that amount from its account's cash (Windlet.Ui#96's decisions 4 and 5), through
/// <see cref="DueProcessManager"/>: subscribed to the orders' metering and the accounts' draws, aligned on the API's undrawn runs. A run waits
/// until its CashDrawnV1 arrives, whether its account is open or closed, and never expires: what the market metered is owed. Its only output
/// is draw-cash, its id the order, so a second send draws nothing. Off until FundingDrawsEnabled.
/// </summary>
public sealed class FundingProcessManager(IFundingEvents events, PlatformApiClient api, MarketPmSettings settings, TimeProvider clock, ILogger<FundingProcessManager> logger)
    : DueProcessManager(events, api, settings, clock, logger,
        new Kind("funding-pm", "draws", $"'{FundingEvents.OrderingPrefix}*' and '{FundingEvents.FundingPrefix}*'", Sender, settings.FundingDrawsPerDay, settings.FundingDrawsEnabled, "ProcessManager:FundingDrawsEnabled"))
{
    public const string Sender = "system:funding-pm";

    protected override async Task<IReadOnlyList<IDue>?> ReadUnsentAsync(CancellationToken ct) => await api.ListUndrawnRunsAsync(ct);

    protected override DueChange? Read(MarketSignal.Event signal) => FundingEvents.Read(signal.Type, signal.Data, signal.Metadata);
}
