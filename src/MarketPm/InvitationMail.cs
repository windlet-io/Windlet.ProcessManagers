namespace Windlet.ProcessManagers.MarketPm;

/// <summary>
/// invitation-pm's process state and what it decides. An invitation waits for its email until the store shows what came of it (sent
/// or refused by the provider), that it ended (joined, declined, cancelled, the workspace closed), or its expiry passes. A command
/// taken is sent again only after <see cref="Resend"/>, since a provider that decided nothing records nothing, and one the API did not
/// take after the retry window, doubled on each failure in a row (<see cref="DispatchLedger"/>); its id makes a second send of one
/// already recorded nothing. No more than the day's ceiling of DIFFERENT invitations goes out: a retry of one counted today spends
/// nothing, the rest wait for the next day, told once. The count is this process's: a restart starts it again.
/// </summary>
public sealed class InvitationMail(int perDay, TimeSpan retry)
{
    /// <summary>The most one read of the unsent answers: with that many, there may be more behind them.</summary>
    public const int Page = 200;
    public static readonly TimeSpan Resend = TimeSpan.FromMinutes(10);

    private readonly Dictionary<string, InvitationToEmail> _waiting = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<InvitationChange> _sinceRead = [];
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

    public void Apply(InvitationChange change)
    {
        Fold(change);
        if (_reading) _sinceRead.Add(change);
    }

    /// <summary>The unsent as read, in place of what it held, with what was folded since <see cref="Reading"/> on it; the last read of an alignment ends the folding.</summary>
    public void Load(IReadOnlyList<InvitationToEmail> unsent, bool last)
    {
        _waiting.Clear();
        foreach (var invitation in unsent) _waiting[invitation.InvitationId] = invitation;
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
        foreach (var expired in _waiting.Values.Where(i => now >= i.ExpiresAt).Select(i => i.InvitationId).ToList()) _waiting.Remove(expired);
        _held = false;
        var due = new List<MarketCommand>();
        foreach (var invitation in _waiting.Values)
        {
            var command = invitation.Command;
            if (_ledger.SentRecently(command)) continue;
            if (!_today.Contains(invitation.InvitationId) && _today.Count >= perDay)
            {
                _held = true;
                continue;
            }
            _today.Add(invitation.InvitationId);
            _ledger.Sending(command, now);
            due.Add(command);
        }
        if (_held && !_told)
        {
            _told = true;
            ceiling = $"the day's {perDay} invitation emails are sent; the rest wait for tomorrow";
        }
        return due;
    }

    public void Answered(MarketCommand command, bool taken, DateTime now)
    {
        if (taken) _ledger.Sent(command, now);
        else _ledger.Failed(command, now);
    }

    /// <summary>The first moment the clock alone could change <see cref="Due"/>: a command held lapses, an invitation expires, the next day comes for those held by the ceiling.</summary>
    public DateTime? NextDue(DateTime now)
    {
        var moments = new List<DateTime?> { _ledger.NextExpiry(), _held ? now.Date.AddDays(1) : null };
        moments.AddRange(_waiting.Values.Select(i => i.ExpiresAt));
        return moments.Where(m => m is not null).Min();
    }

    private void Fold(InvitationChange change)
    {
        switch (change)
        {
            case InvitationChange.Invited invited:
                _waiting[invited.Invitation.InvitationId] = invited.Invitation;
                break;
            case InvitationChange.Settled settled:
                _waiting.Remove(settled.InvitationId);
                break;
            case InvitationChange.WorkspaceClosed closed:
                foreach (var gone in _waiting.Values.Where(i => string.Equals(i.WorkspaceId, closed.WorkspaceId, StringComparison.OrdinalIgnoreCase)).Select(i => i.InvitationId).ToList())
                    _waiting.Remove(gone);
                break;
        }
    }
}
