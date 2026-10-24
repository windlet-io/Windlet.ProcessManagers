using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Windlet.ProcessManagers.MarketPm;

/// <summary>
/// market-pm's loop: read the board, decide (<see cref="MarketDecisions"/>), send what was not sent within the window. It looks
/// on start, again <see cref="MarketPmSettings.SettleMilliseconds"/> after one of the market's events (<see cref="MarketEvents"/>,
/// on a live subscription from the end of the market's streams) and otherwise once <see cref="MarketPmSettings.TickSeconds"/> have
/// passed since the last look ended, for what time decides (a silence, a deadline, a stop's grace). An event only says WHEN to look: every look reads the whole
/// board, so what happened while it was down or not subscribed is read on the first look after. Never two looks at once. Dark
/// (<see cref="MarketPmSettings.DispatchEnabled"/> off), it logs what it would send and sends nothing. One replica runs it.
/// </summary>
public sealed class MarketPmService(PlatformApiClient api, IMarketEvents events, MarketPmSettings settings, TimeProvider clock, ILogger<MarketPmService> logger)
    : BackgroundService
{
    private readonly TelemetryWatch _watch = new(TimeSpan.FromSeconds(settings.PulseFreshSeconds));
    private readonly DispatchLedger _ledger = new(TimeSpan.FromSeconds(settings.ResendSeconds));
    // One look pending at most: the events that arrive together, or during a look or its settle wait, make one more look.
    private readonly Channel<string> _wake = Channel.CreateBounded<string>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

    /// <summary>The sends that failed since the start: each is tried again on a later look.</summary>
    public long FailedSends { get; private set; }

    /// <summary>The events that woke a look before the tick was due, since the start.</summary>
    internal int Wakes => Volatile.Read(ref _wakes);
    private int _wakes;

    /// <summary>How long it waits to subscribe again once the store dropped or ended the subscription.</summary>
    internal TimeSpan Resubscribe { get; init; } = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("market-pm: a tick every {Tick}s and a look {Settle} ms after an event on '{Prefix}*', dispatch {Dispatch}",
            settings.TickSeconds, settings.SettleMilliseconds, MarketEvents.StreamPrefix, settings.DispatchEnabled ? "ENABLED" : "off (dark)");
        await Task.WhenAll(LookAsync(stoppingToken), SubscribeAsync(stoppingToken));
    }

    private async Task LookAsync(CancellationToken ct)
    {
        try
        {
            while (true)
            {
                try { await TickAsync(ct); }
                catch (Exception ex) when (!ct.IsCancellationRequested) { logger.LogError(ex, "market-pm: the tick failed"); }
                if (await WokenAsync(ct) is not { } why) continue;
                logger.LogInformation("market-pm: looks again: {Why}", why);
                // The board is the read model: the event's change reaches it a moment after the store. An event that arrives
                // meanwhile stays for the look after this one, so it has its own wait too.
                await Task.Delay(TimeSpan.FromMilliseconds(settings.SettleMilliseconds), ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    /// <summary>Why an event woke it before the tick was due, or null when the tick came first.</summary>
    private async Task<string?> WokenAsync(CancellationToken ct)
    {
        using var due = CancellationTokenSource.CreateLinkedTokenSource(ct);
        due.CancelAfter(TimeSpan.FromSeconds(settings.TickSeconds));
        try
        {
            await _wake.Reader.WaitToReadAsync(due.Token);
            if (!_wake.Reader.TryRead(out var why)) return null;
            Interlocked.Increment(ref _wakes);
            return why;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>
    /// A live subscription from the end of the market's streams, no checkpoint. On a drop it subscribes again from the end, and
    /// each confirmed subscription makes a look: what happened in between is on the board.
    /// </summary>
    private async Task SubscribeAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await foreach (var signal in events.SubscribeAsync(ct).WithCancellation(ct))
                {
                    if (signal is MarketSignal.Live)
                    {
                        logger.LogInformation("market-pm: live on '{Prefix}*'", MarketEvents.StreamPrefix);
                        _wake.Writer.TryWrite("subscribed");
                    }
                    else if (signal is MarketSignal.Event e && MarketEvents.Why(e.Type) is { } why)
                        _wake.Writer.TryWrite($"{e.Type} on {e.Stream}, {why}");
                }
                logger.LogError("market-pm: the subscription ended; subscribing again from the end");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                logger.LogError("market-pm: the subscription dropped ({Reason}); subscribing again from the end", e.GetBaseException().Message);
            }
            try { await Task.Delay(Resubscribe, ct); }
            catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>One look at the market. The commands it sent (or would have, dark).</summary>
    internal async Task<IReadOnlyList<MarketCommand>> TickAsync(CancellationToken ct)
    {
        if (await api.ReadBoardAsync(ct) is not { } board)
        {
            _watch.Break();
            return [];
        }
        var now = clock.GetUtcNow().UtcDateTime;
        var since = _watch.Observe(board.Telemetry, now);
        _ledger.Align(board, now);
        var sent = new List<MarketCommand>();
        foreach (var command in MarketDecisions.Decide(board, now, since, _ledger.InFlight, settings.Rules))
        {
            if (_ledger.SentRecently(command)) continue;
            if (!settings.DispatchEnabled)
                logger.LogInformation("market-pm (dark) would send {Schema} for {Tenant} {Subject}: {Why}", command.Schema, command.TenantId, Subject(command), command.Why);
            else if (await api.SendAsync(command, ct))
                logger.LogInformation("market-pm sent {Schema} for {Tenant} {Subject}: {Why}", command.Schema, command.TenantId, Subject(command), command.Why);
            else
            {
                FailedSends++;
                continue;
            }
            _ledger.Sent(command, now);
            sent.Add(command);
        }
        return sent;
    }

    private static string Subject(MarketCommand command) => command.Order ?? command.Data["Node"]?.GetValue<string>() ?? string.Empty;
}
