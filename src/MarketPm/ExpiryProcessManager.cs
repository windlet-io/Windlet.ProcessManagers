using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace Windlet.ProcessManagers.MarketPm;

/// <summary>One item stored that expires: the account that stores it, an object's key or an order whose output it is, and when it expires.</summary>
public sealed record StoredToExpire(string AccountId, string? Key, string? OrderId, DateTime ExpiresAt) : IDue
{
    /// <summary>An object by its account and key, an output by its order: what its deletion's event names. The key goes as the hex of its bytes, since keys differ by case and the queue's ids do not.</summary>
    public static string IdOf(string account, string key) => $"{account}/{Convert.ToHexString(System.Text.Encoding.UTF8.GetBytes(key))}";

    string IDue.Id => OrderId ?? IdOf(AccountId, Key!);
    string IDue.Owner => AccountId;
    DateTime? IDue.ExpiresAt => null;
    DateTime? IDue.DueAt => ExpiresAt;

    /// <summary>The one command it takes, on the account's route, its id the item and the moment it expires: a second send of the same expiry deletes nothing more, and one of a later value is a new command.</summary>
    public MarketCommand Command
    {
        get
        {
            var data = new JsonObject { ["TenantId"] = AccountId };
            if (OrderId is not null) data["Order"] = OrderId;
            else data["Key"] = Key;
            var at = ExpiresAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
            return new MarketCommand("expire-storage", "ExpireStorage", AccountId, DeterministicId.V5($"expire-storage:{AccountId}:{OrderId ?? Key}:{at}"), data, "what is stored is kept past its expiry");
        }
    }
}

/// <summary>
/// The events expiry-pm reads. A deletion settles an item: Accounting's ObjectDeletedV1 on the account's ManagingAccount stream (the account its
/// metadata's $correlationId), the market's OutputForgottenV1 and OutputExpiredV1 on an order's stream. What may move an expiry is read again from the
/// API, since the value that decides it may be another level's: an object stored or its value set, an output stored or its value set, an account's or the
/// platform's setting.
/// </summary>
public static class ExpiryEvents
{
    public const string AccountPrefix = "WindletAccounting-ManagingAccount-";
    public const string PlatformPrefix = "WindletAccounting-ConfiguringPlatform-";
    public const string OrderingPrefix = "WindletMarket-Ordering-";
    private const string Setting = "storage.keep_days";
    private static readonly HashSet<string> Moving = new(StringComparer.Ordinal) { "ObjectStoredV1", "ObjectKeepSetV1", "OutputKeepSetV1", "OutputsStoredV1", "OutputsStoredV2" };
    private static readonly HashSet<string> Settings = new(StringComparer.Ordinal) { "TenantSettingSetV1", "PlatformSettingSetV1" };
    private static readonly HashSet<string> Forgetting = new(StringComparer.Ordinal) { "OutputForgottenV1", "OutputExpiredV1" };

    /// <summary>What an event changes, or null for any other event or one that does not name what it changes.</summary>
    public static DueChange? Read(string eventType, ReadOnlyMemory<byte> data, ReadOnlyMemory<byte> metadata)
    {
        if (Moving.Contains(eventType) && eventType != "ObjectStoredV1") return new DueChange.Changed();
        if (eventType != "ObjectStoredV1" && !Settings.Contains(eventType) && !Forgetting.Contains(eventType) && eventType != "ObjectDeletedV1") return null;
        try
        {
            if (eventType == "ObjectStoredV1")
            {
                using var stored = JsonDocument.Parse(data);
                using var by = JsonDocument.Parse(metadata);
                return new DueChange.Changed(Text(by.RootElement, "$correlationId") is { } account && Text(stored.RootElement, "Key") is { } storedKey ? StoredToExpire.IdOf(account, storedKey) : null);
            }
            if (Settings.Contains(eventType))
            {
                using var setting = JsonDocument.Parse(data);
                return Text(setting.RootElement, "Name") == Setting ? new DueChange.Changed() : null;
            }
            using var meta = JsonDocument.Parse(metadata);
            if (Text(meta.RootElement, "$correlationId") is not { } id) return null;
            if (Forgetting.Contains(eventType)) return new DueChange.Settled(id);
            using var body = JsonDocument.Parse(data);
            return Text(body.RootElement, "Key") is { } key ? new DueChange.Settled(StoredToExpire.IdOf(id, key)) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString()) ? value.GetString() : null;
}

/// <summary>The live subscription to the accounts', the platform's and the orders' streams, behind what the code owns: the tests raise its signals.</summary>
public interface IExpiryEvents : IDueEvents;

/// <summary><see cref="IExpiryEvents"/> on KurrentDB, one subscription filtered on the three prefixes.</summary>
public sealed class KurrentExpiryEvents(KurrentDB.Client.KurrentDBClient store)
    : KurrentDueEvents(store, ExpiryEvents.AccountPrefix, ExpiryEvents.PlatformPrefix, ExpiryEvents.OrderingPrefix), IExpiryEvents;

/// <summary>
/// What is stored is deleted once it was kept as long as its own value, the account's or the platform's storage.keep_days says (Windlet.Ui#248), through
/// <see cref="DueProcessManager"/>: aligned on the API's list-expiring-storage, the first to expire first, it sleeps until the first is due and sends
/// expire-storage, which the edge refuses as NOT_DUE unless it is due by then. An item waits until its deletion's event arrives; whatever may move an
/// expiry has the list read again. Off until ExpiryEnabled.
/// </summary>
public sealed class ExpiryProcessManager(IExpiryEvents events, PlatformApiClient api, MarketPmSettings settings, TimeProvider clock, ILogger<ExpiryProcessManager> logger)
    : DueProcessManager(events, api, settings, clock, logger,
        new Kind("expiry-pm", "expiries", $"'{ExpiryEvents.AccountPrefix}*', '{ExpiryEvents.PlatformPrefix}*' and '{ExpiryEvents.OrderingPrefix}*'", Sender, settings.ExpiriesPerDay, settings.ExpiryEnabled, "ProcessManager:ExpiryEnabled"))
{
    public const string Sender = "system:expiry-pm";

    protected override async Task<IReadOnlyList<IDue>?> ReadUnsentAsync(CancellationToken ct) => await api.ListExpiringStorageAsync(ct);

    protected override DueChange? Read(MarketSignal.Event signal) => ExpiryEvents.Read(signal.Type, signal.Data, signal.Metadata);
}
