using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Windlet.ProcessManagers.MarketPm;

/// <summary>
/// market-pm's loop, driven by what happens and by nothing else. Its inputs are the market's events, on a live KurrentDB
/// subscription from the end of the market's streams (<see cref="IMarketEvents"/>), and the nodes' readings and the edge's
/// pulse, on a live queue of its own on the readings exchange (<see cref="IReadings"/>). Its process state
/// (<see cref="MarketState"/>) is the board read once from the API when the subscription is confirmed (on start, and after a
/// drop: what happened while it was not subscribed is on the board), with every event and reading folded in since, and read
/// once more a little later for what the first read was too early to show. After every input it decides
/// (<see cref="MarketDecisions"/>) and sends what was not sent within the window; between inputs it sleeps until the first moment
/// the clock alone could change a decision (<see cref="MarketTimes"/>: a silence, a wait, a deadline, a stop's grace) or a
/// command held lapses. It decides only on a state aligned since the last confirmed subscription. Dark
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

    private readonly Channel<Input> _inputs = Channel.CreateUnbounded<Input>(new UnboundedChannelOptions { SingleReader = true });
    private readonly MarketState _state = new();
    private readonly TelemetryWatch _watch = new(TimeSpan.FromSeconds(settings.PulseFreshSeconds));
    private readonly DispatchLedger _ledger = new(TimeSpan.FromSeconds(settings.ResendSeconds), TimeSpan.FromSeconds(settings.RetrySeconds));
    // What was folded since the subscription was confirmed and before the board was read: folded again onto the board.
    private readonly List<object> _sinceLive = [];
    private bool _aligned, _readingsLive;
    private DateTime? _alignAt, _alignAgainAt, _pulseAt, _trustedSince;
    private int _aligns;

    /// <summary>The sends that failed since the start: each is tried again once the retry window passes.</summary>
    public long FailedSends { get; private set; }

    /// <summary>The board reads since the start: one when the subscription is confirmed, and one more a little later.</summary>
    internal int Aligns => Volatile.Read(ref _aligns);

    /// <summary>How long it waits to subscribe again once the store or the broker dropped or ended a subscription.</summary>
    internal TimeSpan Resubscribe { get; init; } = TimeSpan.FromSeconds(5);

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("market-pm: event-driven on '{Prefix}*' and '{Exchange}', the board read on each subscription, dispatch {Dispatch}",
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
                if (_alignAt is { } align && Now >= align) await AlignAsync(ct);
                if (_alignAgainAt is { } again && Now >= again) await AlignAgainAsync(ct);
                if (!_aligned) continue;
                try { await DecideAsync(ct); }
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
        if (_aligned)
        {
            moments.Add(MarketTimes.NextDue(_state.Snapshot(Pulse), now, _trustedSince, settings.Rules));
            moments.Add(_ledger.NextExpiry());
            if (_trustedSince is not null && _pulseAt is { } pulse)
                moments.Add(pulse + TimeSpan.FromSeconds(settings.PulseFreshSeconds) + TimeSpan.FromMilliseconds(1));
        }
        return moments.Where(m => m is not null).Min();
    }

    private TelemetryPulse Pulse => new(_pulseAt, _readingsLive);

    private void Handle(Input input, DateTime now)
    {
        switch (input)
        {
            case FromStore { Signal: MarketSignal.Live }:
                logger.LogInformation("market-pm: live on '{Prefix}*'; the board is read in {Settle}s", MarketEvents.StreamPrefix, settings.AlignSettleSeconds);
                _aligned = false;
                _sinceLive.Clear();
                (_alignAt, _alignAgainAt) = (now + TimeSpan.FromSeconds(settings.AlignSettleSeconds), null);
                break;
            case FromStore { Signal: MarketSignal.Event e }:
                if (MarketEvents.Read(e.Type, e.Stream, e.Data, e.Metadata) is not { } change) break;
                _state.Apply(change, now);
                if (_alignAt is not null) _sinceLive.Add(change);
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
                if (_alignAt is not null) _sinceLive.Add(r);
                break;
            case FromBroker { Signal: ReadingSignal.Pulse p }:
                if (_pulseAt is null || p.At > _pulseAt) _pulseAt = p.At;
                break;
            case BrokerDropped:
                // A reading sent while it was not connected is gone: no node's silence counts until a whole bound has been heard again.
                _readingsLive = false;
                _watch.Break();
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
        var now = Now;
        _state.Load(board, now);
        foreach (var folded in _sinceLive)
            if (folded is MarketChange change) _state.Apply(change, now);
            else if (folded is ReadingSignal.Reading reading) _state.Apply(reading);
        _sinceLive.Clear();
        (_aligned, _alignAt, _alignAgainAt) = (true, null, now + TimeSpan.FromSeconds(settings.AlignAgainSeconds));
        logger.LogInformation("market-pm: aligned on the board, {Orders} live orders and {Nodes} nodes", _state.Orders, _state.Nodes);
    }

    private async Task AlignAgainAsync(CancellationToken ct)
    {
        Interlocked.Increment(ref _aligns);
        if (await api.ReadBoardAsync(ct) is not { } board)
        {
            _alignAgainAt = Now + TimeSpan.FromSeconds(settings.RetrySeconds);
            return;
        }
        _alignAgainAt = null;
        if (_state.Merge(board, Now) is > 0 and var added)
            logger.LogInformation("market-pm: the second read of the board added {Added} it had not seen", added);
    }

    private async Task DecideAsync(CancellationToken ct)
    {
        var now = Now;
        _trustedSince = _watch.Observe(Pulse, now);
        var board = _state.Snapshot(Pulse);
        _ledger.Align(board, now);
        foreach (var command in MarketDecisions.Decide(board, now, _trustedSince, _ledger.InFlight, settings.Rules))
        {
            if (_ledger.SentRecently(command)) continue;
            if (!settings.DispatchEnabled)
                logger.LogInformation("market-pm (dark) would send {Schema} for {Tenant} {Subject}: {Why}", command.Schema, command.TenantId, Subject(command), command.Why);
            else if (await api.SendAsync(command, ct))
                logger.LogInformation("market-pm sent {Schema} for {Tenant} {Subject}: {Why}", command.Schema, command.TenantId, Subject(command), command.Why);
            else
            {
                FailedSends++;
                _ledger.Failed(command, now);
                continue;
            }
            _ledger.Sent(command, now);
        }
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
