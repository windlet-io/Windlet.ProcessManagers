using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Windlet.ProcessManagers.MarketPm;

/// <summary>
/// Every invitation to a workspace is emailed. Its loop is market-pm's, driven by what happens: Accounting's events on a live
/// subscription filtered to the Collaborating streams, and the API's unsent read when that subscription is confirmed and once more a
/// little later, each with what arrived since the confirmation folded onto it. It decides only once aligned. Between inputs it sleeps
/// until the first moment the clock alone could change a decision (<see cref="InvitationMail.NextDue"/>), never on an interval, and it
/// reads again only when a read came back full and those it held are done. A send never holds the loop: one workspace's commands go in
/// turn in the background, each answer an input. Its only output is send-invitation-email; Accounting's handler owns the provider and
/// records what came of it. Off until InvitationEmailsEnabled: a platform without its sending domain sends nothing.
/// </summary>
public sealed class InvitationProcessManager(IInvitationEvents events, PlatformApiClient api, MarketPmSettings settings, TimeProvider clock, ILogger<InvitationProcessManager> logger)
    : BackgroundService
{
    public const string Sender = "system:invitation-pm";
    private static readonly TimeSpan SubscribeAgain = TimeSpan.FromSeconds(5);
    /// <summary>The longest it sleeps at once: a moment further off is slept towards in steps.</summary>
    private static readonly TimeSpan LongestSleep = TimeSpan.FromHours(1);

    private abstract record Input;
    private sealed record FromStore(MarketSignal Signal) : Input;
    private sealed record StoreDropped : Input;
    private sealed record Answered(MarketCommand Command, bool Taken) : Input;

    private readonly Channel<Input> _inputs = Channel.CreateUnbounded<Input>(new UnboundedChannelOptions { SingleReader = true });
    private readonly InvitationMail _mail = new(settings.InvitationEmailsPerDay, TimeSpan.FromSeconds(settings.RetrySeconds));
    private bool _aligned, _readFull;
    private DateTime? _alignAt, _alignAgainAt;
    private long _failedSends;

    /// <summary>The sends that failed since the start: each is tried again once its retry window passes.</summary>
    public long FailedSends => Interlocked.Read(ref _failedSends);

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!settings.InvitationEmailsEnabled)
        {
            logger.LogInformation("invitation-pm: invitation emails are off (ProcessManager:InvitationEmailsEnabled); nothing is sent");
            return;
        }
        logger.LogInformation("invitation-pm: event-driven on '{Prefix}*', at most {PerDay} emails a day", InvitationEvents.StreamPrefix, settings.InvitationEmailsPerDay);
        await Task.WhenAll(RunAsync(stoppingToken), PumpAsync(stoppingToken));
    }

    private async Task RunAsync(CancellationToken ct)
    {
        try
        {
            while (true)
            {
                await WaitAsync(NextWake(), ct);
                while (_inputs.Reader.TryRead(out var input)) Handle(input);
                if (_alignAt is { } align && Now >= align) await AlignAsync(ct);
                if (_alignAgainAt is { } again && Now >= again) await AlignAgainAsync(ct);
                if (!_aligned) continue;
                // A full read may have left some behind it: they are read once those it brought are done.
                if (_readFull && _mail.Waiting == 0 && _alignAgainAt is null) _alignAgainAt = Now + TimeSpan.FromSeconds(settings.AlignAgainSeconds);
                try { Decide(ct); }
                catch (Exception ex) when (!ct.IsCancellationRequested) { logger.LogError(ex, "invitation-pm: deciding failed"); }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    /// <summary>Until an input arrives or the moment is reached; with no moment, until an input.</summary>
    private async Task WaitAsync(DateTime? until, CancellationToken ct)
    {
        if (_inputs.Reader.TryPeek(out _)) return;
        var delay = until is { } at ? at - Now : Timeout.InfiniteTimeSpan;
        if (until is not null && delay <= TimeSpan.Zero) return;
        if (delay > LongestSleep) delay = LongestSleep;
        using var due = new CancellationTokenSource(delay, clock);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(ct, due.Token);
        try { await _inputs.Reader.WaitToReadAsync(either.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
    }

    private DateTime? NextWake()
    {
        var moments = new List<DateTime?> { _alignAt, _alignAgainAt };
        if (_aligned) moments.Add(_mail.NextDue(Now));
        return moments.Where(m => m is not null).Min();
    }

    private void Handle(Input input)
    {
        switch (input)
        {
            case FromStore { Signal: MarketSignal.Live }:
                logger.LogInformation("invitation-pm: live on '{Prefix}*'; the unsent are read in {Settle}s", InvitationEvents.StreamPrefix, settings.AlignSettleSeconds);
                _aligned = false;
                _readFull = false;
                _mail.Reading();
                (_alignAt, _alignAgainAt) = (Now + TimeSpan.FromSeconds(settings.AlignSettleSeconds), null);
                break;
            case FromStore { Signal: MarketSignal.Event e }:
                if (InvitationEvents.Read(e.Type, e.Data, e.Metadata) is { } change) _mail.Apply(change);
                break;
            case StoreDropped:
                (_aligned, _alignAt, _alignAgainAt) = (false, null, null);
                break;
            case Answered { Taken: true } a:
                logger.LogInformation("invitation-pm sent {Schema} for {Tenant} {Invitation}", a.Command.Schema, a.Command.TenantId, a.Command.Data["InvitationId"]?.GetValue<string>());
                _mail.Answered(a.Command, true, Now);
                break;
            case Answered a:
                Interlocked.Increment(ref _failedSends);
                _mail.Answered(a.Command, false, Now);
                break;
        }
    }

    private async Task AlignAsync(CancellationToken ct)
    {
        if (await api.ListUnsentInvitationsAsync(ct) is not { } unsent)
        {
            _alignAt = Now + TimeSpan.FromSeconds(settings.RetrySeconds);
            return;
        }
        _mail.Load(unsent, last: false);
        (_aligned, _alignAt, _alignAgainAt) = (true, null, Now + TimeSpan.FromSeconds(settings.AlignAgainSeconds));
        logger.LogInformation("invitation-pm: aligned, {Waiting} invitations waiting for their email", _mail.Waiting);
    }

    /// <summary>The unsent read again, in place of the first: the read model may have been behind on it, and only a read can show what was invited while it was not subscribed.</summary>
    private async Task AlignAgainAsync(CancellationToken ct)
    {
        if (await api.ListUnsentInvitationsAsync(ct) is not { } unsent)
        {
            _alignAgainAt = Now + TimeSpan.FromSeconds(settings.RetrySeconds);
            return;
        }
        // After a full read another follows, so the folding goes on: the read model may be behind on what settled meanwhile too.
        _readFull = unsent.Count >= InvitationMail.Page;
        _mail.Load(unsent, last: !_readFull);
        _alignAgainAt = null;
    }

    private void Decide(CancellationToken ct)
    {
        var due = _mail.Due(Now, out var ceiling);
        if (ceiling is not null) logger.LogWarning("invitation-pm: {Ceiling}", ceiling);
        foreach (var workspace in due.GroupBy(c => c.TenantId, StringComparer.Ordinal)) _ = SendAsync(workspace.ToList(), ct);
    }

    /// <summary>One workspace's commands in turn, each answer told to the loop.</summary>
    private async Task SendAsync(IReadOnlyList<MarketCommand> commands, CancellationToken ct)
    {
        try
        {
            foreach (var command in commands) _inputs.Writer.TryWrite(new Answered(command, await api.SendAsync(command, ct, Sender)));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    /// <summary>One live subscription after another: each signal goes to the loop, and an end or a drop is told to it, logged, and followed by a new subscription from the end.</summary>
    private async Task PumpAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await foreach (var signal in events.SubscribeAsync(ct).WithCancellation(ct)) _inputs.Writer.TryWrite(new FromStore(signal));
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
            _inputs.Writer.TryWrite(new StoreDropped());
            // Whatever was invited meanwhile is in the alignment the next confirmation makes.
            try { await Task.Delay(SubscribeAgain, clock, ct); }
            catch (OperationCanceledException) { return; }
        }
    }
}
