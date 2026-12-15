using Windlet.ProcessManagers.MarketPm;
using static Tests.Boards;

namespace Tests;

/// <summary>
/// When the clock alone makes a command due: for each bound, nothing is decided a millisecond before the moment
/// <see cref="MarketTimes.NextDue"/> names, and the command is decided on it, so market-pm sleeping until then misses nothing.
/// </summary>
public class MarketTimesTests
{
    [Test]
    public void A_node_up_is_lost_the_moment_its_silence_passes_the_bound()
    {
        var board = Of([], [Node(heard: Now.AddSeconds(-5))]);
        Assert.That(DueThen(board, Trusted), Is.EqualTo((Now.AddSeconds(85).AddMilliseconds(1), "mark-node-lost")));
    }

    [Test]
    public void A_node_already_silent_is_lost_once_the_readings_have_been_trusted_for_the_whole_bound()
    {
        var board = Of([], [Node(heard: Now.AddSeconds(-100))]);
        Assert.That(DueThen(board, Now), Is.EqualTo((Now.AddSeconds(90), "mark-node-lost")));
        Assert.That(MarketTimes.NextDue(board, Now, null, Rules), Is.Null, "untrusted, no silence counts");
    }

    [Test]
    public void A_queued_order_no_node_takes_fails_the_moment_its_wait_ends()
    {
        Assert.That(DueThen(Of([Queued(deadline: 60)]) with { QueueWaitSeconds = 900 }, null), Is.EqualTo((Now.AddSeconds(890), "fail-job")), "the platform's wait, whatever its run limit");
        Assert.That(DueThen(Of([Queued()]), null), Is.EqualTo((Now.AddSeconds(86390), "fail-job")), "a day when the platform names none");
    }

    [Test]
    public void A_stop_unconfirmed_past_its_grace_and_a_job_past_its_deadline_are_ended_then()
    {
        Assert.That(DueThen(Of([Placed(stopping: Now)], [Node()]), null), Is.EqualTo((Now.AddSeconds(30).AddMilliseconds(1), "end-unconfirmed-stop")));
        Assert.That(DueThen(Of([Placed(started: Now.AddSeconds(-50), deadline: 60)], [Node()]), null), Is.EqualTo((Now.AddSeconds(10).AddMilliseconds(1), "stop-overdue-job")));
    }

    [Test]
    public void The_first_moment_is_named_and_nothing_past_or_never_due()
    {
        var board = Of([Queued("o-1"), Queued("o-2", queued: Now.AddSeconds(-50)), Placed("o-3", started: Now.AddSeconds(-50))], [Node(heard: Now.AddSeconds(-5))]) with { QueueWaitSeconds = 60 };
        Assert.That(MarketTimes.NextDue(board, Now, Trusted, Rules), Is.EqualTo(Now.AddSeconds(10)), "o-2's wait");
        Assert.That(MarketTimes.NextDue(Of([Queued(queued: Now.AddSeconds(-61))]) with { QueueWaitSeconds = 60 }, Now, null, Rules), Is.Null, "already due: decided now, not slept on");
        Assert.That(MarketTimes.NextDue(Of([Placed(started: Now)], [Node()]), Now, null, Rules), Is.Null, "no deadline, no stop: nothing the clock decides");
    }

    /// <summary>The moment named and the one command decided on it, having checked nothing is decided a millisecond before.</summary>
    private static (DateTime, string)? DueThen(Board board, DateTime? trustedSince)
    {
        if (MarketTimes.NextDue(board, Now, trustedSince, Rules) is not { } due) return null;
        Assert.That(MarketDecisions.Decide(board, due.AddMilliseconds(-1), trustedSince, [], Rules), Is.Empty, "a millisecond before");
        return (due, MarketDecisions.Decide(board, due, trustedSince, [], Rules).Single().Schema);
    }
}
