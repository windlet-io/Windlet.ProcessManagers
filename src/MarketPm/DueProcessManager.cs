using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Windlet.ProcessManagers.MarketPm;

/// <summary>
/// The loop of a command that is due once per thing it is for (an email to send, cash to draw), its only output that command, whose handler
/// in Accounting records what came of it. Driven by what happens: the events on a live subscription, and the API's read of what waits when that subscription is
/// confirmed and once more a little later, each with what arrived since the confirmation folded onto it. It decides only once aligned.
/// Between inputs it sleeps until the first moment the clock alone could change a decision (<see cref="DueQueue.NextDue"/>), never on an
/// interval, and it reads again only when a read came back full and those it held are done. A send never holds the loop: one owner's
/// commands go in turn in the background, each answer an input. Off until its kind's switch is on: it then reads and sends nothing.
/// </summary>
public abstract class DueProcessManager(IDueEvents events, PlatformApiClient api, MarketPmSettings settings, TimeProvider clock, ILogger logger, DueProcessManager.Kind kind)
    : BackgroundService
{
    /// <summary>What sets one process manager apart: its name in the logs, what it sends (a plural noun), the streams it reads, who it says it is, its ceiling a day and the switch that turns it on.</summary>
    public sealed record Kind(string Name, string What, string Streams, string Sender, int PerDay, bool Enabled, string Switch);

    private static readonly TimeSpan SubscribeAgain = TimeSpan.FromSeconds(5);
    /// <summary>The longest it sleeps at once: a moment further off is slept towards in steps.</summary>
    private static readonly TimeSpan LongestSleep = TimeSpan.FromHours(1);

    private abstract record Input;
    private sealed record FromStore(MarketSignal Signal) : Input;
    private sealed record StoreDropped : Input;
    private sealed record Answered(MarketCommand Command, bool Taken) : Input;

    private readonly Channel<Input> _inputs = Channel.CreateUnbounded<Input>(new UnboundedChannelOptions { SingleReader = true });
    private readonly DueQueue _mail = new(kind.PerDay, TimeSpan.FromSeconds(settings.RetrySeconds), kind.What);
    private bool _aligned, _readFull;
    private DateTime? _alignAt, _alignAgainAt;
    private long _failedSends, _handled;

    /// <summary>The sends that failed since the start: each is tried again once its retry window passes.</summary>
    public long FailedSends => Interlocked.Read(ref _failedSends);

    /// <summary>The inputs the loop has handled since the start (events, answers, drops): what a test waits on before it moves the clock, never a delay.</summary>
    public long Handled => Interlocked.Read(ref _handled);

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    /// <summary>What still waits, as the API reads it; null when the read fails, never an empty list.</summary>
    protected abstract Task<IReadOnlyList<IDue>?> ReadUnsentAsync(CancellationToken ct);

    /// <summary>What an event changes, or null for any other event.</summary>
    protected abstract DueChange? Read(MarketSignal.Event signal);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!kind.Enabled)
        {
            logger.LogInformation("{Name}: {What} are off ({Switch}); nothing is sent", kind.Name, kind.What, kind.Switch);
            return;
        }
        logger.LogInformation("{Name}: event-driven on {Streams}, at most {PerDay} {What} a day", kind.Name, kind.Streams, kind.PerDay, kind.What);
        await Task.WhenAll(RunAsync(stoppingToken), PumpAsync(stoppingToken));
    }

    private async Task RunAsync(CancellationToken ct)
    {
        try
        {
            while (true)
            {
                await WaitAsync(NextWake(), ct);
                while (_inputs.Reader.TryRead(out var input))
                {
                    Handle(input);
                    Interlocked.Increment(ref _handled);
                }
                if (_alignAt is { } align && Now >= align) await AlignAsync(ct);
                if (_alignAgainAt is { } again && Now >= again) await AlignAgainAsync(ct);
                if (!_aligned) continue;
                // A full read may have left some behind it: they are read once those it brought are done.
                if (_readFull && _mail.Waiting == 0 && _alignAgainAt is null) _alignAgainAt = Now + TimeSpan.FromSeconds(settings.AlignAgainSeconds);
                try { Decide(ct); }
                catch (Exception ex) when (!ct.IsCancellationRequested) { logger.LogError(ex, "{Name}: deciding failed", kind.Name); }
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
                logger.LogInformation("{Name}: live on {Streams}; what waits is read in {Settle}s", kind.Name, kind.Streams, settings.AlignSettleSeconds);
                _aligned = false;
                _readFull = false;
                _mail.Reading();
                (_alignAt, _alignAgainAt) = (Now + TimeSpan.FromSeconds(settings.AlignSettleSeconds), null);
                break;
            case FromStore { Signal: MarketSignal.Event e }:
                if (Read(e) is not { } change) break;
                if (change is DueChange.Changed changed)
                {
                    _mail.Unsettle(changed.Id);
                    // Read again a little later, as an alignment is, with what arrives meanwhile folded onto it; one pending read covers every change before it.
                    if (!_aligned || _alignAgainAt is not null) break;
                    _mail.ReadingAgain();
                    _alignAgainAt = Now + TimeSpan.FromSeconds(settings.AlignAgainSeconds);
                    break;
                }
                _mail.Apply(change);
                break;
            case StoreDropped:
                (_aligned, _alignAt, _alignAgainAt) = (false, null, null);
                break;
            case Answered { Taken: true } a:
                logger.LogInformation("{Name} sent {Schema} for {Tenant}", kind.Name, a.Command.Schema, a.Command.TenantId);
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
        if (await ReadUnsentAsync(ct) is not { } unsent)
        {
            _alignAt = Now + TimeSpan.FromSeconds(settings.RetrySeconds);
            return;
        }
        _mail.Load(unsent, last: false);
        (_aligned, _alignAt, _alignAgainAt) = (true, null, Now + TimeSpan.FromSeconds(settings.AlignAgainSeconds));
        logger.LogInformation("{Name}: aligned, {Waiting} {What} waiting", kind.Name, _mail.Waiting, kind.What);
    }

    /// <summary>The unsent read again, in place of the first: the read model may have been behind on it, and only a read can show what became due while it was not subscribed.</summary>
    private async Task AlignAgainAsync(CancellationToken ct)
    {
        if (await ReadUnsentAsync(ct) is not { } unsent)
        {
            _alignAgainAt = Now + TimeSpan.FromSeconds(settings.RetrySeconds);
            return;
        }
        // After a full read another follows, so the folding goes on: the read model may be behind on what settled meanwhile too.
        _readFull = unsent.Count >= DueQueue.Page;
        _mail.Load(unsent, last: !_readFull);
        _alignAgainAt = null;
    }

    private void Decide(CancellationToken ct)
    {
        var due = _mail.Due(Now, out var ceiling);
        if (ceiling is not null) logger.LogWarning("{Name}: {Ceiling}", kind.Name, ceiling);
        foreach (var owner in due.GroupBy(c => c.TenantId, StringComparer.Ordinal)) _ = SendAsync(owner.ToList(), ct);
    }

    /// <summary>One owner's commands in turn, each answer told to the loop.</summary>
    private async Task SendAsync(IReadOnlyList<MarketCommand> commands, CancellationToken ct)
    {
        try
        {
            foreach (var command in commands) _inputs.Writer.TryWrite(new Answered(command, await api.SendAsync(command, ct, kind.Sender)));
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
                logger.LogError("{Name}: the subscription ended; subscribing again from the end", kind.Name);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                logger.LogError("{Name}: the subscription dropped ({Reason}); subscribing again from the end", kind.Name, e.GetBaseException().Message);
            }
            _inputs.Writer.TryWrite(new StoreDropped());
            // Whatever became due meanwhile is in the alignment the next confirmation makes.
            try { await Task.Delay(SubscribeAgain, clock, ct); }
            catch (OperationCanceledException) { return; }
        }
    }
}
