namespace Windlet.ProcessManagers.MarketPm;

/// <summary>One command that may be due: what it is for, whose route it goes on, when it is no longer worth sending (null: never), the command, and when it becomes due (null: now).</summary>
public interface IDue
{
    string Id { get; }
    string Owner { get; }
    DateTime? ExpiresAt { get; }
    MarketCommand Command { get; }
    DateTime? DueAt => null;
}

/// <summary>What an event changes for what waits.</summary>
public abstract record DueChange
{
    public sealed record Asked(IDue Due) : DueChange;
    /// <summary>It waits for nothing any more: what came of its command is recorded, or what it was for ended.</summary>
    public sealed record Settled(string Id) : DueChange;
    public sealed record OwnerClosed(string Owner) : DueChange;
    /// <summary>What waits may have changed in a way only the API's read says (a value another level decides): read it again. Id, when it
    /// names one, is made anew, so a settling of it folded before is not folded onto that read.</summary>
    public sealed record Changed(string? Id = null) : DueChange;
}

/// <summary>
/// A due process manager's state and what it decides. What is due waits until the store shows what came of its command (an email sent or
/// refused by the provider, cash drawn), that what it was for ended, or its expiry passes. A command taken is sent again only after <see cref="Resend"/>, since a
/// provider that decided nothing records nothing, and one the API did not take after the retry window, doubled on each failure in a row
/// (<see cref="DispatchLedger"/>); its id makes a second send of one already recorded nothing. No more than the day's ceiling of
/// DIFFERENT commands goes out: a retry of one counted today spends nothing, the rest wait for the next day, told once. The count is this
/// process's: a restart starts it again.
/// </summary>
public sealed class DueQueue(int perDay, TimeSpan retry, string what)
{
    /// <summary>The most one read of the unsent answers: with that many, there may be more behind them.</summary>
    public const int Page = 200;
    public static readonly TimeSpan Resend = TimeSpan.FromMinutes(10);

    private readonly Dictionary<string, IDue> _waiting = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<DueChange> _sinceRead = [];
    private readonly HashSet<string> _today = new(StringComparer.OrdinalIgnoreCase);
    private readonly DispatchLedger _ledger = new(Resend, retry);
    private DateOnly _day;
    private bool _reading, _held, _told;

    public int Waiting => _waiting.Count;

    /// <summary>A read of the unsent is coming: what is folded from now on is folded again onto it.</summary>
    public void Reading()
    {
        _sinceRead.Clear();
        _reading = true;
    }

    /// <summary>One made anew after it settled: the settling folded before is no longer folded onto a read.</summary>
    public void Unsettle(string? id)
    {
        if (id is not null) _sinceRead.RemoveAll(c => c is DueChange.Settled s && string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>A read again is coming: what is folded from now on is folded onto it, and so is what a read under way already waits to fold.</summary>
    public void ReadingAgain()
    {
        if (!_reading) Reading();
    }

    public void Apply(DueChange change)
    {
        Fold(change);
        if (_reading) _sinceRead.Add(change);
    }

    /// <summary>The unsent as read, in place of what it held, with what was folded since <see cref="Reading"/> on it; the last read of an alignment ends the folding.</summary>
    public void Load(IReadOnlyList<IDue> unsent, bool last)
    {
        _waiting.Clear();
        foreach (var due in unsent) _waiting[due.Id] = due;
        foreach (var change in _sinceRead) Fold(change);
        if (!last) return;
        _sinceRead.Clear();
        _reading = false;
    }

    /// <summary>The commands to send now, each counted against the day and held until its answer; ceiling says, once a day, that some wait for tomorrow.</summary>
    public IReadOnlyList<MarketCommand> Due(DateTime now, out string? ceiling)
    {
        ceiling = null;
        _ledger.Lapse(now);
        var today = DateOnly.FromDateTime(now);
        if (today != _day)
        {
            (_day, _told) = (today, false);
            _today.Clear();
        }
        foreach (var expired in _waiting.Values.Where(e => now >= e.ExpiresAt).Select(e => e.Id).ToList()) _waiting.Remove(expired);
        _held = false;
        var due = new List<MarketCommand>();
        foreach (var email in _waiting.Values)
        {
            if (now < email.DueAt) continue;
            var command = email.Command;
            if (_ledger.SentRecently(command)) continue;
            if (!_today.Contains(email.Id) && _today.Count >= perDay)
            {
                _held = true;
                continue;
            }
            _today.Add(email.Id);
            _ledger.Sending(command, now);
            due.Add(command);
        }
        if (_held && !_told)
        {
            _told = true;
            ceiling = $"the day's {perDay} {what} are sent; the rest wait for tomorrow";
        }
        return due;
    }

    public void Answered(MarketCommand command, bool taken, DateTime now)
    {
        if (taken) _ledger.Sent(command, now);
        else _ledger.Failed(command, now);
    }

    /// <summary>The first moment the clock alone could change <see cref="Due"/>: a command held lapses, an email expires, one becomes due, the next day comes for those held by the ceiling.</summary>
    public DateTime? NextDue(DateTime now)
    {
        var moments = new List<DateTime?> { _ledger.NextExpiry(), _held ? now.Date.AddDays(1) : null };
        moments.AddRange(_waiting.Values.Select(e => e.ExpiresAt));
        moments.AddRange(_waiting.Values.Select(e => e.DueAt).Where(d => d > now));
        return moments.Where(m => m is not null).Min();
    }

    private void Fold(DueChange change)
    {
        switch (change)
        {
            case DueChange.Asked asked:
                _waiting[asked.Due.Id] = asked.Due;
                break;
            case DueChange.Settled settled:
                _waiting.Remove(settled.Id);
                break;
            case DueChange.OwnerClosed closed:
                foreach (var gone in _waiting.Values.Where(e => string.Equals(e.Owner, closed.Owner, StringComparison.OrdinalIgnoreCase)).Select(e => e.Id).ToList())
                    _waiting.Remove(gone);
                break;
        }
    }
}
