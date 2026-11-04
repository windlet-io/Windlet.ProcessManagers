using Microsoft.Extensions.Logging;

namespace Windlet.ProcessManagers.MarketPm;

/// <summary>
/// Every invitation to a workspace is emailed, through <see cref="DueProcessManager"/>: subscribed to the Collaborating streams, aligned on the
/// API's unsent invitations. Its only output is send-invitation-email.
/// </summary>
public sealed class InvitationProcessManager(IInvitationEvents events, PlatformApiClient api, MarketPmSettings settings, TimeProvider clock, ILogger<InvitationProcessManager> logger)
    : DueProcessManager(events, api, settings, clock, logger, new Kind("invitation-pm", "invitation emails", $"'{InvitationEvents.StreamPrefix}*'", Sender, settings.InvitationEmailsPerDay, settings.InvitationEmailsEnabled, "ProcessManager:InvitationEmailsEnabled"))
{
    public const string Sender = "system:invitation-pm";

    protected override async Task<IReadOnlyList<IDue>?> ReadUnsentAsync(CancellationToken ct) => await api.ListUnsentInvitationsAsync(ct);

    protected override DueChange? Read(MarketSignal.Event signal) => InvitationEvents.Read(signal.Type, signal.Data, signal.Metadata);
}
