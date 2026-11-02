namespace Windlet.ProcessManagers.MarketPm;

/// <summary>One email that may be due: what it is for, whose route its command goes on, when no email goes any more, and the one command it takes.</summary>
public interface IEmailDue
{
    string Id { get; }
    string Owner { get; }
    DateTime? ExpiresAt { get; }
    MarketCommand Command { get; }
}

/// <summary>What an event changes for the emails waiting.</summary>
public abstract record EmailChange
{
    public sealed record Asked(IEmailDue Email) : EmailChange;
    /// <summary>It waits for nothing any more: its email's fate is recorded, or what it was for ended.</summary>
    public sealed record Settled(string Id) : EmailChange;
    public sealed record OwnerClosed(string Owner) : EmailChange;
}

/// <summary>
/// An email process manager's state and what it decides. An email waits until the store shows what came of it (sent or refused by the
/// provider), that what it was for ended, or its expiry passes. A command taken is sent again only after <see cref="Resend"/>, since a
/// provider that decided nothing records nothing, and one the API did not take after the retry window, doubled on each failure in a row
/// (<see cref="DispatchLedger"/>); its id makes a second send of one already recorded nothing. No more than the day's ceiling of
/// DIFFERENT emails goes out: a retry of one counted today spends nothing, the rest wait for the next day, told once. The count is this
/// process's: a restart starts it again.
/// </summary>
public sealed class EmailQueue(int perDay, TimeSpan retry, string what)
{
    /// <summary>The most one read of the unsent answers: with that many, there may be more behind them.</summary>
    public const int Page = 200;
    public static readonly TimeSpan Resend = TimeSpan.FromMinutes(10);

    private readonly Dictionary<string, IEmailDue> _waiting = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<EmailChange> _sinceRead = [];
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

    public void Apply(EmailChange change)
    {
        Fold(change);
        if (_reading) _sinceRead.Add(change);
    }

    /// <summary>The unsent as read, in place of what it held, with what was folded since <see cref="Reading"/> on it; the last read of an alignment ends the folding.</summary>
    public void Load(IReadOnlyList<IEmailDue> unsent, bool last)
    {
        _waiting.Clear();
        foreach (var email in unsent) _waiting[email.Id] = email;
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
            ceiling = $"the day's {perDay} {what} emails are sent; the rest wait for tomorrow";
        }
        return due;
    }

    public void Answered(MarketCommand command, bool taken, DateTime now)
    {
        if (taken) _ledger.Sent(command, now);
        else _ledger.Failed(command, now);
    }

    /// <summary>The first moment the clock alone could change <see cref="Due"/>: a command held lapses, an email expires, the next day comes for those held by the ceiling.</summary>
    public DateTime? NextDue(DateTime now)
    {
        var moments = new List<DateTime?> { _ledger.NextExpiry(), _held ? now.Date.AddDays(1) : null };
        moments.AddRange(_waiting.Values.Select(e => e.ExpiresAt));
        return moments.Where(m => m is not null).Min();
    }

    private void Fold(EmailChange change)
    {
        switch (change)
        {
            case EmailChange.Asked asked:
                _waiting[asked.Email.Id] = asked.Email;
                break;
            case EmailChange.Settled settled:
                _waiting.Remove(settled.Id);
                break;
            case EmailChange.OwnerClosed closed:
                foreach (var gone in _waiting.Values.Where(e => string.Equals(e.Owner, closed.Owner, StringComparison.OrdinalIgnoreCase)).Select(e => e.Id).ToList())
                    _waiting.Remove(gone);
                break;
        }
    }
}
