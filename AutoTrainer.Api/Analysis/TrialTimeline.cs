using AutoTrainer.Api.Contracts;

namespace AutoTrainer.Api.Analysis;

// One animal's candidate trials in start order, as FindTrials.py's trial_times: a trial's position is its index
// here, and reload counts are differences of positions.
internal sealed class TrialTimeline
{
    private readonly Entry[] _entries;

    private TrialTimeline(Entry[] entries) => _entries = entries;

    public int Count => _entries.Length;

    public static TrialTimeline Build(IEnumerable<TrialTimingRecord> trials, TimeZoneInfo zone)
    {
        var placed = trials
            .Select(t => (Trial: t, Start: AsUtc(t.StartedAt), Day: LocalDateRange.LocalDate(t.StartedAt, zone)))
            // The script keeps the earliest of each (day, trial number) pair.
            .GroupBy(x => (x.Day, x.Trial.Identifier))
            .Select(g => g.OrderBy(x => x.Start).ThenBy(x => x.Trial.SessionId, StringComparer.Ordinal).First())
            .OrderBy(x => x.Start)
            .ThenBy(x => x.Trial.Identifier)
            .ThenBy(x => x.Trial.SessionId, StringComparer.Ordinal)
            .ToArray();

        var entries = new Entry[placed.Length];
        for (var i = 0; i < placed.Length; i++)
        {
            var (trial, start, day) = placed[i];
            var end = trial.CaptureEndedAt ?? trial.EndedAt;

            TimeSpan? duration = end is { } e
                ? AsUtc(e) - start
                : i + 1 < placed.Length ? placed[i + 1].Start - start : null;

            // Checked after the fallback is chosen (the script's fillna, then where): a negative recorded duration is
            // dropped, not replaced by the next trial's start.
            if (duration < TimeSpan.Zero)
                duration = null;

            entries[i] = new Entry(trial.SessionId, trial.Identifier, start, day, duration);
        }

        return new TrialTimeline(entries);
    }

    // The latest trial that started at or before `utc` (searchsorted side='right' - 1), even if it has ended.
    public int? PositionAt(DateTime utc)
    {
        var t = AsUtc(utc);
        int lo = 0, hi = _entries.Length;
        while (lo < hi)
        {
            var mid = (lo + hi) / 2;
            if (_entries[mid].Start <= t)
                lo = mid + 1;
            else
                hi = mid;
        }

        return lo == 0 ? null : lo - 1;
    }

    public HeadFixationTrialRefDto Ref(int position)
    {
        var e = _entries[position];
        return new HeadFixationTrialRefDto(e.SessionId, e.Identifier, e.Day);
    }

    public (TimeSpan Duration, int Position)? Longest(int from, int to)
    {
        (TimeSpan Duration, int Position)? best = null;
        for (var i = from; i <= to; i++)
        {
            // Strictly greater, so a tie keeps the earlier trial, as pandas' idxmax does.
            if (_entries[i].Duration is { } d && (best is null || d > best.Value.Duration))
                best = (d, i);
        }

        return best;
    }

    private static DateTime AsUtc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);

    private sealed record Entry(string SessionId, int Identifier, DateTime Start, DateOnly Day, TimeSpan? Duration);
}
