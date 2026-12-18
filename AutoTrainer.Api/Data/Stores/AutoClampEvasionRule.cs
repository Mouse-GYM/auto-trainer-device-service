using AutoTrainer.Api.Contracts;
using AutoTrainer.Api.Data.Entities;

namespace AutoTrainer.Api.Data.Stores;

// A trial and what the evasion rule says about it. Evasion is null when the trial has no analysis result to judge.
public sealed class JudgedTrial
{
    public required Trial Trial { get; init; }
    public bool AutoClampEngaged { get; init; }
    public AutoClampEvasion? Evasion { get; init; }
}

// The one definition of an autoclamp evasion: the mouse consumed food in a trial during which autoclamp was enabled
// but never engaged. The session filter, the session counts and the trial rows all read it from here, as a query over
// what is stored now, because results, attempts and the enabled state can each arrive or be corrected later.
//
// When in doubt it reports: an engagement counts only when a recorded time places it in the trial, and an unknown
// enabled state is Undetermined rather than None.
public static class AutoClampEvasionRule
{
    // Call this on a query outside any lambda (assign the result to a local first): EF cannot translate a call to it
    // from inside one.
    public static IQueryable<JudgedTrial> Judge(this IQueryable<Trial> trials, AnimalDbContext db) => trials
        // With one bound missing, the trial is judged at the single moment that was recorded.
        .Select(t => new
        {
            Trial = t,
            From = t.StartedAt ?? t.CaptureEndedAt,
            To = t.CaptureEndedAt ?? t.StartedAt
        })
        // There is one clamp, so attempts never overlap, and only the latest one begun by the end of the trial can
        // reach into it. Looking at just that one is an index seek; testing every attempt would scan all earlier ones
        // for each trial. It is matched by time, not by session, because an attempt's session can be missing.
        .Select(x => new
        {
            x.Trial,
            Engaged = db.AutoClampAttempts
                .Where(a => a.OccurredAt <= x.To)
                .OrderByDescending(a => a.OccurredAt).ThenByDescending(a => a.EventIndex)
                .Take(1)
                .Any(a => a.OccurredAt >= x.From || a.ReleaseTonePlayedAt >= x.From
                    || a.PreDisengagedAt >= x.From || a.DisengagedAt >= x.From)
        })
        .Select(x => new JudgedTrial
        {
            Trial = x.Trial,
            AutoClampEngaged = x.Engaged,
            Evasion = x.Trial.IntertrialResult == null ? null
                : x.Trial.IntertrialResult.FoodConsumed <= 0 || x.Trial.AutoClampEnabled == false || x.Engaged
                    ? AutoClampEvasion.None
                    : x.Trial.AutoClampEnabled == true ? AutoClampEvasion.Confirmed : AutoClampEvasion.Undetermined
        });
}
