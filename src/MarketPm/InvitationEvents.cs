using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using KurrentDB.Client;

namespace Windlet.ProcessManagers.MarketPm;

/// <summary>One invitation to email: the workspace it is to, its id, and when it expires, past which no email goes.</summary>
public sealed record InvitationToEmail(string WorkspaceId, string InvitationId, DateTime? ExpiresAt = null) : IEmailDue
{
    string IEmailDue.Id => InvitationId;
    string IEmailDue.Owner => WorkspaceId;

    /// <summary>The one command it takes, its id what it is for, on the workspace's route.</summary>
    public MarketCommand Command => new("send-invitation-email", "SendInvitationEmail", WorkspaceId, DeterministicId.V5($"send-invitation-email:{InvitationId}"),
        new JsonObject { ["CorrelationId"] = WorkspaceId, ["TenantId"] = WorkspaceId, ["InvitationId"] = InvitationId }, "an invitation waits for its email");
}

/// <summary>
/// The events the invitation process manager reads, Accounting's on the Collaborating streams, read as the Synchroniser reads them:
/// the workspace is the metadata's $correlationId, never a guess.
/// </summary>
public static class InvitationEvents
{
    public const string StreamPrefix = "WindletAccounting-Collaborating-";
    private const string InvitedEvent = "MemberInvitedV1";
    private const string ClosedEvent = "WorkspaceClosedV1";
    private static readonly HashSet<string> Settling = new(StringComparer.Ordinal)
    {
        "InvitationEmailedV1", "InvitationEmailRejectedV1", "MemberJoinedV1", "InvitationDeclinedV1", "InvitationCancelledV1"
    };

    /// <summary>What an event changes, or null for any other event or one that does not name what it changes.</summary>
    public static EmailChange? Read(string eventType, ReadOnlyMemory<byte> data, ReadOnlyMemory<byte> metadata)
    {
        if (eventType is not (InvitedEvent or ClosedEvent) && !Settling.Contains(eventType)) return null;
        try
        {
            using var meta = JsonDocument.Parse(metadata);
            using var body = JsonDocument.Parse(data);
            var workspace = Text(meta.RootElement, "$correlationId");
            if (eventType == ClosedEvent) return workspace is null ? null : new EmailChange.OwnerClosed(workspace);
            if (Text(body.RootElement, "InvitationId") is not { } invitation) return null;
            if (eventType != InvitedEvent) return new EmailChange.Settled(invitation);
            if (workspace is null) return null;
            DateTime? expires = body.RootElement.TryGetProperty("ExpiresAt", out var e) && e.ValueKind == JsonValueKind.String && e.TryGetDateTime(out var at) ? at.ToUniversalTime() : null;
            return new EmailChange.Asked(new InvitationToEmail(workspace, invitation, expires));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString()) ? value.GetString() : null;
}

/// <summary>A live subscription to the streams one email process manager reads, behind what the code owns: the tests raise its signals.</summary>
public interface IEmailEvents
{
    IAsyncEnumerable<MarketSignal> SubscribeAsync(CancellationToken ct);
}

/// <summary><see cref="IEmailEvents"/> on KurrentDB, as <see cref="KurrentMarketEvents"/> subscribes to the market's streams.</summary>
public abstract class KurrentEmailEvents(KurrentDBClient store, string prefix) : IEmailEvents
{
    public async IAsyncEnumerable<MarketSignal> SubscribeAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var filter = new SubscriptionFilterOptions(StreamFilter.Prefix(prefix));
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

/// <summary>The live subscription to the Collaborating streams.</summary>
public interface IInvitationEvents : IEmailEvents;

/// <summary><see cref="IInvitationEvents"/> on KurrentDB.</summary>
public sealed class KurrentInvitationEvents(KurrentDBClient store) : KurrentEmailEvents(store, InvitationEvents.StreamPrefix), IInvitationEvents;
