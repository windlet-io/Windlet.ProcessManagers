using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Windlet.ProcessManagers.MarketPm;

/// <summary>
/// market-pm's loop, every <see cref="MarketPmSettings.TickSeconds"/>: read the board, decide (<see cref="MarketDecisions"/>),
/// send what was not sent within the window. It holds no subscription: reading the whole board on every tick is its alignment,
/// so nothing that happened while it was down is missed. Dark (<see cref="MarketPmSettings.DispatchEnabled"/> off), it logs what
/// it would send and sends nothing. One replica runs it.
/// </summary>
public sealed class MarketPmService(PlatformApiClient api, MarketPmSettings settings, TimeProvider clock, ILogger<MarketPmService> logger) : BackgroundService
{
    private readonly TelemetryWatch _watch = new(TimeSpan.FromSeconds(settings.PulseFreshSeconds));
    private readonly DispatchLedger _ledger = new(TimeSpan.FromSeconds(settings.ResendSeconds));

    /// <summary>The sends that failed since the start: each is tried again on a later tick.</summary>
    public long FailedSends { get; private set; }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("market-pm: a tick every {Tick}s, dispatch {Dispatch}", settings.TickSeconds, settings.DispatchEnabled ? "ENABLED" : "off (dark)");
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(settings.TickSeconds));
        try
        {
            do
            {
                try { await TickAsync(stoppingToken); }
                catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogError(ex, "market-pm: the tick failed"); }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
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
