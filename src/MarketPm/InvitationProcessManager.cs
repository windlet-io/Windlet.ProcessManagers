using Microsoft.Extensions.Logging;

namespace Windlet.ProcessManagers.MarketPm;

/// <summary>
/// Every invitation to a workspace is emailed, through <see cref="EmailProcessManager"/>: subscribed to the Collaborating streams, aligned on the
/// API's unsent invitations. Its only output is send-invitation-email.
/// </summary>
public sealed class InvitationProcessManager(IInvitationEvents events, PlatformApiClient api, MarketPmSettings settings, TimeProvider clock, ILogger<InvitationProcessManager> logger)
    : EmailProcessManager(events, api, settings, clock, logger, new Kind("invitation-pm", "invitation", InvitationEvents.StreamPrefix, Sender, settings.InvitationEmailsPerDay))
{
    public const string Sender = "system:invitation-pm";

    protected override async Task<IReadOnlyList<IEmailDue>?> ReadUnsentAsync(CancellationToken ct) => await api.ListUnsentInvitationsAsync(ct);

    protected override EmailChange? Read(MarketSignal.Event signal) => InvitationEvents.Read(signal.Type, signal.Data, signal.Metadata);
}
