namespace AutoTrainer.Api.Jobs;

internal enum WakeAction
{
    Sleep,
    Run,
    Skip,
    Exhausted,
}

internal readonly record struct WakeDecision(
    WakeAction Action, DateTime Occurrence = default, TimeSpan Delay = default, bool NextMovedEarlier = false);

// Every DateTime here is UTC (Kind = Utc), which Cronos requires.
internal sealed class OccurrenceTracker(CronExpression cron)
{
    internal static readonly TimeSpan MaxSleep = TimeSpan.FromMinutes(1);

    internal static readonly TimeSpan MissedGrace = TimeSpan.FromMinutes(1);

    private DateTime? _lastRun;

    public DateTime? Next { get; private set; }

    public void ScheduleAfter(DateTime fromUtc) => Next = NextAfter(fromUtc);

    public void Completed(DateTime occurrence, DateTime finishedUtc)
    {
        _lastRun = occurrence;
        Next = NextAfter(finishedUtc);
    }

    public WakeDecision Decide(DateTime nowUtc)
    {
        if (Next is not { } next)
            return new(WakeAction.Exhausted);

        if (nowUtc < next)
        {
            var movedEarlier = false;

            // The wall clock moved backward past an occurrence; normal operation never takes this branch.
            if (NextAfter(nowUtc) is { } earliest && earliest < next)
            {
                Next = next = earliest;
                movedEarlier = true;
            }

            var remaining = next - nowUtc;
            var delay = remaining < MaxSleep ? remaining : MaxSleep;

            // Task.Delay truncates to milliseconds, so a sub-millisecond remainder would spin.
            return new(WakeAction.Sleep, Delay: TimeSpan.FromMilliseconds(Math.Ceiling(delay.TotalMilliseconds)),
                NextMovedEarlier: movedEarlier);
        }

        // An occurrence reached this late is treated like one missed during downtime.
        if (nowUtc - next > MissedGrace)
        {
            Next = NextAfter(nowUtc);
            return new(WakeAction.Skip, Occurrence: next);
        }

        return new(WakeAction.Run, Occurrence: next);
    }

    // Skipping _lastRun stops a backward step right after a run from repeating it.
    private DateTime? NextAfter(DateTime fromUtc)
    {
        var next = cron.GetNextOccurrence(fromUtc);

        return next is { } n && n == _lastRun ? cron.GetNextOccurrence(n) : next;
    }
}
