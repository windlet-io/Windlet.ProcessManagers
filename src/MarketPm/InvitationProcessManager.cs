using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Windlet.ProcessManagers.MarketPm;

/// <summary>
/// Every invitation to a workspace is emailed to the address it names. It learns of one from Accounting's MemberInvitedV1 on a live
/// subscription filtered to the Collaborating streams, and from list-unsent-invitations each time that subscription is confirmed and
/// every InvitationRealignMinutes: what was invited while it was down, or not sent for a failure that decided nothing, which only
/// time can retry. Its only output is send-invitation-email; Accounting's handler owns the provider and records what came of it. Off
/// until InvitationEmailsEnabled: a platform without its sending domain sends nothing.
/// </summary>
public sealed class InvitationProcessManager(IInvitationEvents events, PlatformApiClient api, MarketPmSettings settings, TimeProvider clock, ILogger<InvitationProcessManager> logger)
    : BackgroundService
{
    public const string Sender = "system:invitation-pm";
    private static readonly TimeSpan SubscribeAgain = TimeSpan.FromSeconds(5);
    private readonly InvitationMailer _mailer = new(settings.InvitationEmailsPerDay, clock);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!settings.InvitationEmailsEnabled)
        {
            logger.LogInformation("invitation-pm: invitation emails are off (ProcessManager:InvitationEmailsEnabled); nothing is sent");
            return;
        }
        logger.LogInformation("invitation-pm: streams '{Prefix}*', at most {PerDay} emails a day, the unsent read again every {Minutes} min",
            InvitationEvents.StreamPrefix, settings.InvitationEmailsPerDay, settings.InvitationRealignMinutes);
        await Task.WhenAll(SubscribeAsync(stoppingToken), RealignAsync(stoppingToken));
    }

    private async Task SubscribeAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await foreach (var signal in events.SubscribeAsync(ct))
                {
                    if (signal is MarketSignal.Live)
                    {
                        logger.LogInformation("invitation-pm: live on '{Prefix}*'", InvitationEvents.StreamPrefix);
                        await AlignAsync(ct);
                    }
                    else if (signal is MarketSignal.Event e && InvitationEvents.Invited(e.Type, e.Data, e.Metadata) is { } invitation)
                        await SendAsync(invitation, ct);
                }
                logger.LogError("invitation-pm: the subscription ended; subscribing again from the end");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                logger.LogError("invitation-pm: the subscription dropped ({Reason}); subscribing again from the end", e.GetBaseException().Message);
            }
            // Whatever was invited meanwhile is in the alignment the next confirmation makes.
            try { await Task.Delay(SubscribeAgain, clock, ct); }
            catch (OperationCanceledException) { return; }
        }
    }

    private async Task RealignAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(settings.InvitationRealignMinutes), clock);
        try
        {
            while (await timer.WaitForNextTickAsync(ct)) await AlignAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    private async Task AlignAsync(CancellationToken ct)
    {
        var unsent = await api.ListUnsentInvitationsAsync(ct);
        if (unsent is null) return;
        foreach (var invitation in unsent) await SendAsync(invitation, ct);
    }

    private async Task SendAsync(InvitationToEmail invitation, CancellationToken ct)
    {
        if (!_mailer.Take(invitation, out var refusal))
        {
            if (refusal is not null) logger.LogError("invitation-pm: {Refusal}", refusal);
            return;
        }
        if (!await api.SendAsync(invitation.Command, ct, Sender)) _mailer.Release(invitation);
    }
}
