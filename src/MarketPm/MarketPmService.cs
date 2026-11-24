using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Windlet.ProcessManagers.MarketPm;

/// <summary>
/// market-pm's loop, driven by what happens and by nothing else. Its inputs are the market's events, on a live KurrentDB
/// subscription from the end of the market's streams (<see cref="IMarketEvents"/>), and the nodes' readings and the edge's
/// pulse, on a live queue of its own on the readings exchange (<see cref="IReadings"/>). Its process state
/// (<see cref="MarketState"/>) is the board read from the API when the store subscription is confirmed (on start, and after a
/// drop: what happened while it was not subscribed is on the board) and read again a little later for what the first read was
/// too early or too late to show, each time with every event and reading folded in since the confirmation, and with every
/// one folded in after. After every input it decides
/// (<see cref="MarketDecisions"/>) and sends what was not sent within the window; between inputs it sleeps until the first moment
/// the clock alone could change a decision (<see cref="MarketTimes"/>: a silence, a wait, a deadline, a stop's grace, a free node's idle notice) or a
/// command held lapses. A send never holds the loop: the commands of one decision go to the API in the background, those about
/// one order or node in turn and the others side by side, and each answer comes back as an input, so a command the API is slow
/// to answer (one it waits on the market for, which never comes) delays nothing else. It decides only on a state aligned since the last confirmed subscription. Dark
/// (<see cref="MarketPmSettings.DispatchEnabled"/> off), it logs what it would send and sends nothing. One replica runs it.
/// </summary>
public sealed class MarketPmService(PlatformApiClient api, IMarketEvents events, IReadings readings, MarketPmSettings settings, TimeProvider clock,
    ILogger<MarketPmService> logger) : BackgroundService
{
    private abstract record Input;
    private sealed record FromStore(MarketSignal Signal) : Input;
    private sealed record StoreDropped : Input;
    private sealed record FromBroker(ReadingSignal Signal) : Input;
    private sealed record BrokerDropped : Input;
    private sealed record Answered(MarketCommand Command, bool Taken) : Input;

    private readonly Channel<Input> _inputs = Channel.CreateUnbounded<Input>(new UnboundedChannelOptions { SingleReader = true });
    private readonly MarketState _state = new();
    private readonly TelemetryWatch _watch = new(TimeSpan.FromSeconds(settings.PulseFreshSeconds));
    private readonly DispatchLedger _ledger = new(TimeSpan.FromSeconds(settings.ResendSeconds), TimeSpan.FromSeconds(settings.RetrySeconds));
    // What was folded since the store subscription was confirmed, until the second read: folded again onto each read, the
    // changes in turn and then each node's latest reading.
    private readonly List<MarketChange> _sinceLive = [];
    private readonly Dictionary<string, ReadingSignal.Reading> _readSinceLive = new(StringComparer.Ordinal);
    /// <summary>The longest it sleeps at once: a moment further off is slept towards in steps.</summary>
    private static readonly TimeSpan LongestSleep = TimeSpan.FromHours(1);
    private bool _aligned, _readingsLive;
    private DateTime? _alignAt, _alignAgainAt, _pulseAt, _trustedSince;
    private int _aligns;

    /// <summary>The sends that failed since the start: each is tried again once the retry window passes.</summary>
    public long FailedSends { get; private set; }

    /// <summary>The board reads since the start: one when the store subscription is confirmed, and one more a little later.</summary>
    internal int Aligns => Volatile.Read(ref _aligns);

    /// <summary>How long it waits to subscribe again once the store or the broker dropped or ended a subscription.</summary>
    internal TimeSpan Resubscribe { get; init; } = TimeSpan.FromSeconds(5);

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("market-pm: event-driven on '{Prefix}*' and '{Exchange}', the board read on each store subscription, dispatch {Dispatch}",
            MarketEvents.StreamPrefix, settings.ReadingsExchange, settings.DispatchEnabled ? "ENABLED" : "off (dark)");
        await Task.WhenAll(RunAsync(stoppingToken),
            PumpAsync("the market's events", ct => events.SubscribeAsync(ct), s => new FromStore(s), new StoreDropped(), stoppingToken),
            PumpAsync("the readings", ct => readings.SubscribeAsync(ct), s => new FromBroker(s), new BrokerDropped(), stoppingToken));
    }

    private async Task RunAsync(CancellationToken ct)
    {
        try
        {
            while (true)
            {
                await WaitAsync(NextWake(Now), ct);
                while (_inputs.Reader.TryRead(out var input)) Handle(input, Now);
                // A node's silence counts only on a state aligned for the whole bound: until aligned the trust is broken, so the
                // readings get the whole bound to reach the nodes the board brings; aligned, a pulse gone stale breaks it at once.
                if (_aligned) _trustedSince = _watch.Observe(Pulse, Now);
                else
                {
                    _watch.Break();
                    _trustedSince = null;
                }
                if (_alignAt is { } align && Now >= align) await AlignAsync(ct);
                if (_alignAgainAt is { } again && Now >= again) await AlignAgainAsync(ct);
                if (!_aligned) continue;
                try { Decide(ct); }
                catch (Exception ex) when (!ct.IsCancellationRequested) { logger.LogError(ex, "market-pm: deciding failed"); }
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

    /// <summary>
    /// The first moment something is due: an alignment, a decision of the clock's, a command held that lapses, and the edge's
    /// pulse going stale while it is trusted, so a pulse that stops breaks the trust then and not when the pulse comes back.
    /// </summary>
    private DateTime? NextWake(DateTime now)
    {
        var moments = new List<DateTime?> { _alignAt, _alignAgainAt };
        if (_trustedSince is not null && _pulseAt is { } pulse)
            moments.Add(pulse + TimeSpan.FromSeconds(settings.PulseFreshSeconds) + TimeSpan.FromMilliseconds(1));
        if (_aligned)
        {
            moments.Add(MarketTimes.NextDue(_state.Snapshot(Pulse), now, _trustedSince, settings.Rules));
            moments.Add(_ledger.NextExpiry());
        }
        return moments.Where(m => m is not null).Min();
    }

    private bool Folding => _alignAt is not null || _alignAgainAt is not null;

    private TelemetryPulse Pulse => new(_pulseAt, _readingsLive);

    private void Handle(Input input, DateTime now)
    {
        switch (input)
        {
            case FromStore { Signal: MarketSignal.Live }:
                logger.LogInformation("market-pm: live on '{Prefix}*'; the board is read in {Settle}s", MarketEvents.StreamPrefix, settings.AlignSettleSeconds);
                _aligned = false;
                // What was placed and ended while it was not subscribed was seen by nobody here: no node counts as free from before the gap.
                _state.Watch(now);
                _sinceLive.Clear();
                _readSinceLive.Clear();
                (_alignAt, _alignAgainAt) = (now + TimeSpan.FromSeconds(settings.AlignSettleSeconds), null);
                break;
            case FromStore { Signal: MarketSignal.Event e }:
                if (MarketEvents.Read(e.Type, e.Stream, e.Data, e.Metadata) is not { } change) break;
                _state.Apply(change, now);
                if (Folding) _sinceLive.Add(change);
                break;
            case StoreDropped:
                // Until it is subscribed again and aligned, what it supervises may miss what happens: it decides nothing.
                (_aligned, _alignAt, _alignAgainAt) = (false, null, null);
                break;
            case FromBroker { Signal: ReadingSignal.Live }:
                logger.LogInformation("market-pm: live on '{Exchange}'", settings.ReadingsExchange);
                _readingsLive = true;
                break;
            case FromBroker { Signal: ReadingSignal.Reading r }:
                _state.Apply(r);
                if (Folding && (!_readSinceLive.TryGetValue(r.NodeId, out var held) || r.ReceivedAt > held.ReceivedAt)) _readSinceLive[r.NodeId] = r;
                break;
            case FromBroker { Signal: ReadingSignal.Pulse p }:
                if (_pulseAt is null || p.At > _pulseAt) _pulseAt = p.At;
                break;
            case BrokerDropped:
                // A reading sent while it was not connected is gone: no node's silence counts until a whole bound has been heard again.
                _readingsLive = false;
                _watch.Break();
                break;
            case Answered { Taken: true } a:
                logger.LogInformation("market-pm sent {Schema} for {Tenant} {Subject}: {Why}", a.Command.Schema, a.Command.TenantId, Subject(a.Command), a.Command.Why);
                _ledger.Sent(a.Command, now);
                IdleMailAsked(a.Command, now);
                break;
            case Answered a:
                FailedSends++;
                _ledger.Failed(a.Command, now);
                break;
        }
    }

    private async Task AlignAsync(CancellationToken ct)
    {
        Interlocked.Increment(ref _aligns);
        if (await api.ReadBoardAsync(ct) is not { } board)
        {
            _alignAt = Now + TimeSpan.FromSeconds(settings.RetrySeconds);
            return;
        }
        Load(board);
        (_aligned, _alignAt, _alignAgainAt) = (true, null, Now + TimeSpan.FromSeconds(settings.AlignAgainSeconds));
        logger.LogInformation("market-pm: aligned on the board, {Orders} live orders and {Nodes} nodes", _state.Orders, _state.Nodes);
    }

    /// <summary>
    /// The board read again, in place of the first: the read model may have been behind on the first read (an order ended or
    /// queued while market-pm was not subscribed and not folded yet), and only a read can show it.
    /// </summary>
    private async Task AlignAgainAsync(CancellationToken ct)
    {
        Interlocked.Increment(ref _aligns);
        if (await api.ReadBoardAsync(ct) is not { } board)
        {
            _alignAgainAt = Now + TimeSpan.FromSeconds(settings.RetrySeconds);
            return;
        }
        Load(board);
        _alignAgainAt = null;
        _sinceLive.Clear();
        _readSinceLive.Clear();
        logger.LogInformation("market-pm: aligned again on the board, {Orders} live orders and {Nodes} nodes", _state.Orders, _state.Nodes);
    }

    /// <summary>The board in place of what was supervised, and every event and reading since the confirmation folded onto it.</summary>
    private void Load(Board board)
    {
        var now = Now;
        _state.Load(board, now);
        foreach (var change in _sinceLive) _state.Apply(change, now);
        foreach (var reading in _readSinceLive.Values) _state.Apply(reading);
    }

    private void Decide(CancellationToken ct)
    {
        var now = Now;
        var board = _state.Snapshot(Pulse);
        _ledger.Align(board, now);
        var sending = new List<MarketCommand>();
        foreach (var command in MarketDecisions.Decide(board, now, _trustedSince, _ledger.InFlight, settings.Rules))
        {
            if (_ledger.SentRecently(command)) continue;
            if (!settings.DispatchEnabled)
            {
                logger.LogInformation("market-pm (dark) would send {Schema} for {Tenant} {Subject}: {Why}", command.Schema, command.TenantId, Subject(command), command.Why);
                _ledger.Sent(command, now);
                IdleMailAsked(command, now);
                continue;
            }
            _ledger.Sending(command, now);
            sending.Add(command);
        }
        foreach (var subject in sending.GroupBy(c => $"{c.TenantId}|{Subject(c)}", StringComparer.Ordinal)) _ = SendAsync(subject.ToList(), ct);
    }

    /// <summary>
    /// The email of an idle stretch taken by the API, or logged while dark, is not decided again when its resend window lapses, only
    /// after <see cref="IdleMail.Again"/> and while nothing is recorded of it.
    /// </summary>
    private void IdleMailAsked(MarketCommand command, DateTime now)
    {
        if (command.Schema == MarketDecisions.IdleEmailSchema && command.Data["Node"]?.GetValue<string>() is { } node
            && DateTime.TryParse(command.Data["Since"]?.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var since))
            _state.IdleMailAsked(command.TenantId, node, since.ToUniversalTime(), now);
    }

    /// <summary>One order's or node's commands, in the order decided, each answer told to the loop.</summary>
    private async Task SendAsync(IReadOnlyList<MarketCommand> commands, CancellationToken ct)
    {
        try
        {
            foreach (var command in commands) _inputs.Writer.TryWrite(new Answered(command, await api.SendAsync(command, ct)));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    /// <summary>
    /// One live subscription after another: each signal goes to the loop, and an end or a drop is told to it, logged, and
    /// followed by a new subscription from the end.
    /// </summary>
    private async Task PumpAsync<T>(string what, Func<CancellationToken, IAsyncEnumerable<T>> subscribe, Func<T, Input> input, Input dropped, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await foreach (var signal in subscribe(ct).WithCancellation(ct)) _inputs.Writer.TryWrite(input(signal));
                logger.LogError("market-pm: the subscription to {What} ended; subscribing again", what);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                logger.LogError("market-pm: the subscription to {What} dropped ({Reason}); subscribing again", what, e.GetBaseException().Message);
            }
            _inputs.Writer.TryWrite(dropped);
            try { await Task.Delay(Resubscribe, ct); }
            catch (OperationCanceledException) { return; }
        }
    }

    private static string Subject(MarketCommand command) => command.Order ?? command.Data["Node"]?.GetValue<string>() ?? string.Empty;
}
