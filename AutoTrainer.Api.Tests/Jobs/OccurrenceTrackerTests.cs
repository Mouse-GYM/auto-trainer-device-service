using AutoTrainer.Api.Jobs;
using Cronos;
using Xunit;
using static AutoTrainer.Api.Tests.Jobs.JobTest;

namespace AutoTrainer.Api.Tests.Jobs;

public class OccurrenceTrackerTests
{
    private static OccurrenceTracker Tracker(string cron = "0 2 * * *") => new(CronExpression.Parse(cron));

    [Fact]
    public void ScheduleAfter_PicksTheFirstOccurrenceStrictlyAfter()
    {
        var tracker = Tracker();

        tracker.ScheduleAfter(Utc(2026, 1, 1, 1));
        Assert.Equal(Utc(2026, 1, 1, 2), tracker.Next);

        tracker.ScheduleAfter(Utc(2026, 1, 1, 2));
        Assert.Equal(Utc(2026, 1, 2, 2), tracker.Next);
    }

    [Fact]
    public void Decide_BeforeNext_SleepsTheRemainderCappedAtMaxSleep()
    {
        var tracker = Tracker();
        tracker.ScheduleAfter(Utc(2026, 1, 1, 1));

        var early = tracker.Decide(Utc(2026, 1, 1, 1));
        Assert.Equal(WakeAction.Sleep, early.Action);
        Assert.Equal(OccurrenceTracker.MaxSleep, early.Delay);

        var late = tracker.Decide(Utc(2026, 1, 1, 1, 59, 30));
        Assert.Equal(WakeAction.Sleep, late.Action);
        Assert.Equal(TimeSpan.FromSeconds(30), late.Delay);
    }

    [Fact]
    public void Decide_RoundsASubMillisecondRemainderUp()
    {
        var tracker = Tracker();
        tracker.ScheduleAfter(Utc(2026, 1, 1, 1));

        var decision = tracker.Decide(Utc(2026, 1, 1, 1, 59, 59).AddTicks(9_995_000));

        Assert.Equal(WakeAction.Sleep, decision.Action);
        Assert.Equal(TimeSpan.FromMilliseconds(1), decision.Delay);
    }

    [Fact]
    public void Decide_FromTheOccurrenceThroughMissedGrace_Runs()
    {
        var tracker = Tracker();
        tracker.ScheduleAfter(Utc(2026, 1, 1, 1));

        Assert.Equal(new WakeDecision(WakeAction.Run, Utc(2026, 1, 1, 2)), tracker.Decide(Utc(2026, 1, 1, 2)));
        Assert.Equal(new WakeDecision(WakeAction.Run, Utc(2026, 1, 1, 2)), tracker.Decide(Utc(2026, 1, 1, 2, 1)));
    }

    [Fact]
    public void Decide_PastMissedGrace_SkipsAndReschedulesFromNow()
    {
        var tracker = Tracker();
        tracker.ScheduleAfter(Utc(2026, 1, 1, 1));

        var decision = tracker.Decide(Utc(2026, 1, 1, 2, 1).AddTicks(1));

        Assert.Equal(new WakeDecision(WakeAction.Skip, Utc(2026, 1, 1, 2)), decision);
        Assert.Equal(Utc(2026, 1, 2, 2), tracker.Next);
    }

    [Fact]
    public void Completed_SchedulesFromTheFinish_SkippingOverrunOccurrences()
    {
        var tracker = Tracker("* * * * *");

        tracker.Completed(Utc(2026, 1, 1, 12, 1), Utc(2026, 1, 1, 12, 4, 30));

        Assert.Equal(Utc(2026, 1, 1, 12, 5), tracker.Next);
    }

    [Fact]
    public void Decide_AfterABackwardStepPastAnEarlierOccurrence_MovesNextEarlier()
    {
        var tracker = Tracker();
        tracker.ScheduleAfter(Utc(2029, 1, 1, 3));
        Assert.Equal(Utc(2029, 1, 2, 2), tracker.Next);

        var decision = tracker.Decide(Utc(2026, 1, 1, 1, 59));

        Assert.Equal(WakeAction.Sleep, decision.Action);
        Assert.True(decision.NextMovedEarlier);
        Assert.Equal(Utc(2026, 1, 1, 2), tracker.Next);
    }

    [Fact]
    public void Decide_AfterABackwardStepIntoTheOccurrenceThatRan_DoesNotRepeatIt()
    {
        var tracker = Tracker();
        tracker.Completed(Utc(2026, 1, 1, 2), Utc(2026, 1, 1, 2, 0, 5));

        var decision = tracker.Decide(Utc(2026, 1, 1, 1, 59, 50));

        Assert.Equal(WakeAction.Sleep, decision.Action);
        Assert.False(decision.NextMovedEarlier);
        Assert.Equal(Utc(2026, 1, 2, 2), tracker.Next);
    }

    [Fact]
    public void Decide_InNormalOperation_NeverMovesNext()
    {
        var tracker = Tracker();
        tracker.ScheduleAfter(Utc(2026, 1, 1, 1));

        for (var now = Utc(2026, 1, 1, 1); now < Utc(2026, 1, 1, 2); now = now.AddMinutes(1))
        {
            var decision = tracker.Decide(now);

            Assert.Equal(WakeAction.Sleep, decision.Action);
            Assert.False(decision.NextMovedEarlier);
        }
    }

    [Fact]
    public void Decide_WithNoLaterOccurrence_IsExhausted()
    {
        var tracker = Tracker();

        tracker.ScheduleAfter(Utc(9999, 12, 31, 3));

        Assert.Null(tracker.Next);
        Assert.Equal(WakeAction.Exhausted, tracker.Decide(Utc(9999, 12, 31, 3)).Action);
    }
}
