using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace Windlet.ProcessManagers.MarketPm;

/// <summary>One answer to email: the account it was written to, its id, and when it stops being worth sending, a week after it was posted.</summary>
public sealed record SupportReplyToEmail(string AccountId, string ReplyId, DateTime? ExpiresAt = null) : IDue
{
    public static readonly TimeSpan Within = TimeSpan.FromDays(7);

    string IDue.Id => ReplyId;
    string IDue.Owner => AccountId;

    /// <summary>The one command it takes, its id what it is for, on the account's route.</summary>
    public MarketCommand Command => new("send-support-reply-email", "SendSupportReplyEmail", AccountId, DeterministicId.V5($"send-support-reply-email:{ReplyId}"),
        new JsonObject { ["TenantId"] = AccountId, ["ReplyId"] = ReplyId }, "an answer waits for its email");
}

/// <summary>
/// The events the support email process manager reads, Accounting's on the ManagingAccount streams: the account is the metadata's
/// $correlationId and when an answer was posted its $applies, as the Synchroniser reads them.
/// </summary>
public static class SupportEmailEvents
{
    public const string StreamPrefix = "WindletAccounting-ManagingAccount-";
    private const string PostedEvent = "SupportReplyPostedV3";
    private const string ClosedEvent = "AccountClosedV1";

    /// <summary>What an event changes, or null for any other event or one that does not name what it changes.</summary>
    public static DueChange? Read(string eventType, ReadOnlyMemory<byte> data, ReadOnlyMemory<byte> metadata)
    {
        if (eventType is not (PostedEvent or ClosedEvent or "SupportReplyEmailedV1" or "SupportReplyEmailRejectedV1")) return null;
        try
        {
            using var meta = JsonDocument.Parse(metadata);
            using var body = JsonDocument.Parse(data);
            var account = Text(meta.RootElement, "$correlationId");
            if (eventType == ClosedEvent) return account is null ? null : new DueChange.OwnerClosed(account);
            if (Text(body.RootElement, "ReplyId") is not { } reply) return null;
            if (eventType != PostedEvent) return new DueChange.Settled(reply);
            if (account is null) return null;
            DateTime? posted = DateTime.TryParse(Text(meta.RootElement, "$applies"), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var at) ? at : null;
            return new DueChange.Asked(new SupportReplyToEmail(account, reply, posted + SupportReplyToEmail.Within));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString()) ? value.GetString() : null;
}

/// <summary>The live subscription to the ManagingAccount streams, behind what the code owns: the tests raise its signals.</summary>
public interface ISupportEmailEvents : IDueEvents;

/// <summary><see cref="ISupportEmailEvents"/> on KurrentDB.</summary>
public sealed class KurrentSupportEmailEvents(KurrentDB.Client.KurrentDBClient store) : KurrentDueEvents(store, SupportEmailEvents.StreamPrefix), ISupportEmailEvents;

/// <summary>
/// Every answer to a person is emailed, through <see cref="DueProcessManager"/>: subscribed to the ManagingAccount streams, aligned on the API's
/// unsent answers. An answer waits until its email is recorded as sent or refused, its account closes or a week has passed. Its only output is send-support-reply-email.
/// </summary>
public sealed class SupportEmailProcessManager(ISupportEmailEvents events, PlatformApiClient api, MarketPmSettings settings, TimeProvider clock, ILogger<SupportEmailProcessManager> logger)
    : DueProcessManager(events, api, settings, clock, logger, new Kind("support-email-pm", "support answer emails", $"'{SupportEmailEvents.StreamPrefix}*'", Sender, settings.SupportEmailsPerDay, settings.InvitationEmailsEnabled, "ProcessManager:InvitationEmailsEnabled"))
{
    public const string Sender = "system:support-email-pm";

    protected override async Task<IReadOnlyList<IDue>?> ReadUnsentAsync(CancellationToken ct) => await api.ListUnsentSupportRepliesAsync(ct);

    protected override DueChange? Read(MarketSignal.Event signal) => SupportEmailEvents.Read(signal.Type, signal.Data, signal.Metadata);
}
