using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using KurrentDB.Client;

namespace Windlet.ProcessManagers.MarketPm;

/// <summary>One invitation to email: the workspace it is to, and its id.</summary>
public sealed record InvitationToEmail(string WorkspaceId, string InvitationId)
{
    /// <summary>The one command it takes, its id what it is for, on the workspace's route.</summary>
    public MarketCommand Command => new("send-invitation-email", "SendInvitationEmail", WorkspaceId, DeterministicId.V5($"send-invitation-email:{InvitationId}"),
        new JsonObject { ["CorrelationId"] = WorkspaceId, ["TenantId"] = WorkspaceId, ["InvitationId"] = InvitationId }, "an invitation waits for its email");
}

/// <summary>
/// The event the invitation process manager reads: Accounting's MemberInvitedV1 on the Collaborating streams, read as the
/// Synchroniser reads it: the workspace is the metadata's $correlationId, never a guess.
/// </summary>
public static class InvitationEvents
{
    public const string StreamPrefix = "WindletAccounting-Collaborating-";

    /// <summary>The invitation an event asks to email, or null for any other event or one that names no workspace or invitation.</summary>
    public static InvitationToEmail? Invited(string eventType, ReadOnlyMemory<byte> data, ReadOnlyMemory<byte> metadata)
    {
        if (!string.Equals(eventType, "MemberInvitedV1", StringComparison.Ordinal)) return null;
        try
        {
            using var meta = JsonDocument.Parse(metadata);
            using var body = JsonDocument.Parse(data);
            var workspace = meta.RootElement.TryGetProperty("$correlationId", out var w) && w.ValueKind == JsonValueKind.String ? w.GetString() : null;
            var invitation = body.RootElement.TryGetProperty("InvitationId", out var i) && i.ValueKind == JsonValueKind.String ? i.GetString() : null;
            return string.IsNullOrWhiteSpace(workspace) || string.IsNullOrWhiteSpace(invitation) ? null : new InvitationToEmail(workspace, invitation);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>The live subscription to the Collaborating streams, behind what the code owns: the tests raise its signals.</summary>
public interface IInvitationEvents
{
    IAsyncEnumerable<MarketSignal> SubscribeAsync(CancellationToken ct);
}

/// <summary><see cref="IInvitationEvents"/> on KurrentDB, as <see cref="KurrentMarketEvents"/> subscribes to the market's streams.</summary>
public sealed class KurrentInvitationEvents(KurrentDBClient store) : IInvitationEvents
{
    public async IAsyncEnumerable<MarketSignal> SubscribeAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var filter = new SubscriptionFilterOptions(StreamFilter.Prefix(InvitationEvents.StreamPrefix));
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
