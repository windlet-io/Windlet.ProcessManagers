namespace Windlet.ProcessManagers.MarketPm;

/// <summary>
/// What the invitation process manager sends, and how much: one send-invitation-email per invitation within a window (a live event
/// and an alignment that both see it send once; Accounting records the email once it is sent, so a command for one already emailed
/// sends nothing), and no more than the day's ceiling of DIFFERENT invitations. A retry of one already counted today spends nothing;
/// a flood of new ones stops at the cap, logged, and waits for the next day's alignment.
/// </summary>
public sealed class InvitationMailer(int perDay, TimeProvider clock)
{
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(10);
    private readonly Dictionary<string, DateTime> _recent = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _today = new(StringComparer.OrdinalIgnoreCase);
    private DateOnly _day;

    /// <summary>True when this invitation is to be sent now; it then counts against the day and is held for the window.</summary>
    public bool Take(InvitationToEmail invitation, out string? refusal)
    {
        lock (_recent)
        {
            var now = clock.GetUtcNow().UtcDateTime;
            refusal = null;
            foreach (var old in _recent.Where(r => now - r.Value > Window).Select(r => r.Key).ToList()) _recent.Remove(old);
            if (_recent.ContainsKey(invitation.InvitationId)) return false;
            var today = DateOnly.FromDateTime(now);
            if (today != _day) { _day = today; _today.Clear(); }
            if (!_today.Contains(invitation.InvitationId) && _today.Count >= perDay)
            {
                refusal = $"the day's {perDay} invitation emails are sent; the rest wait for tomorrow's alignment";
                return false;
            }
            _today.Add(invitation.InvitationId);
            _recent[invitation.InvitationId] = now;
            return true;
        }
    }

    /// <summary>The command never reached Accounting: the invitation is not held for the window, the next alignment sends it.</summary>
    public void Release(InvitationToEmail invitation)
    {
        lock (_recent) _recent.Remove(invitation.InvitationId);
    }
}
