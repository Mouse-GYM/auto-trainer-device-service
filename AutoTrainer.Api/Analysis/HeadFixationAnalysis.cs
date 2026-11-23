using AutoTrainer.Api.Contracts;

namespace AutoTrainer.Api.Analysis;

// Reproduces FindTrials.py's head-fixation table (auto_clamp_df plus longest_trial) from stored attempts and trials,
// and adds the summary, per-day and per-animal aggregates.
public static class HeadFixationAnalysis
{
    public static HeadFixationReportDto Build(LocalDateRange range, IReadOnlyList<AnimalHeadFixationSource> animals,
        bool perAnimalSummaries, TimeZoneInfo zone)
    {
        var rows = new List<HeadFixationAttemptDto>();
        var incomplete = new List<(string Animal, DateOnly Day)>();

        foreach (var animal in animals)
        {
            var timeline = TrialTimeline.Build(animal.Source.Trials, zone);

            foreach (var attempt in animal.Source.Attempts)
            {
                if (attempt.DisengagedAt is null)
                {
                    incomplete.Add((animal.Identifier, LocalDateRange.LocalDate(attempt.EngagedAt, zone)));
                    continue;
                }

                rows.Add(BuildRow(animal, attempt, attempt.DisengagedAt.Value, timeline, zone));
            }
        }

        rows = [.. rows.OrderBy(r => DateTime.SpecifyKind(r.StartTime, DateTimeKind.Utc))
            .ThenBy(r => r.AnimalIdentifier, StringComparer.Ordinal)];

        var days = range.Days()
            .Select(day => new HeadFixationDayDto(day,
                Summarize(rows.Where(r => r.Day == day), incomplete.Count(i => i.Day == day))))
            .ToList();

        var perAnimal = perAnimalSummaries
            ? animals
                .Select(a => (Animal: a,
                    Rows: rows.Where(r => r.AnimalIdentifier == a.Identifier).ToList(),
                    Incomplete: incomplete.Count(i => i.Animal == a.Identifier)))
                .Where(x => x.Rows.Count > 0 || x.Incomplete > 0)
                .Select(x => new HeadFixationAnimalDto(x.Animal.Identifier, x.Animal.Name,
                    Summarize(x.Rows, x.Incomplete)))
                .ToList()
            : null;

        return new HeadFixationReportDto(range.Start, range.End, rows, Summarize(rows, incomplete.Count), days,
            perAnimal);
    }

    // FindTrials.py formats with int(round(seconds)); Python's round() is half-to-even. Keep ToEven explicit:
    // AwayFromZero would silently break parity.
    public static int WholeSeconds(TimeSpan span) => (int)Math.Round(span.TotalSeconds, MidpointRounding.ToEven);

    private static HeadFixationAttemptDto BuildRow(AnimalHeadFixationSource animal, ClampAttemptRecord attempt,
        DateTime disengagedAt, TrialTimeline timeline, TimeZoneInfo zone)
    {
        var success = attempt.PreDisengagedAt is not null;
        var startTime = attempt.EngagedAt;
        var endTime = attempt.PreDisengagedAt ?? disengagedAt;

        var startPos = timeline.PositionAt(startTime);
        // A failure's end trial is its start trial, whatever trial was running when the clamp let go.
        var endPos = success ? timeline.PositionAt(endTime) : startPos;

        // The script reports 0 for every failure, even one with no trial at all.
        int? reload = success
            ? startPos is { } s && endPos is { } e ? e - s : null
            : 0;

        var longest = startPos is { } from && endPos is { } to ? timeline.Longest(from, to) : null;

        return new HeadFixationAttemptDto(
            animal.Identifier, animal.Name, attempt.SessionId, LocalDateRange.LocalDate(startTime, zone),
            startTime, endTime, WholeSeconds(Utc(endTime) - Utc(startTime)), success, reload,
            startPos is { } sp ? timeline.Ref(sp) : null,
            endPos is { } ep ? timeline.Ref(ep) : null,
            longest is { } l ? WholeSeconds(l.Duration) : null,
            longest is { } lp ? timeline.Ref(lp.Position) : null,
            startPos is null ? null : reload + 1,
            disengagedAt, WholeSeconds(Utc(disengagedAt) - Utc(startTime)), attempt.PreDisengagedAt,
            attempt.ReleaseTonePlayedAt, attempt.ReleaseToneFrequency, attempt.ReleaseToneDuration,
            attempt.EngagedIntensity, attempt.PreDisengageIntensity, attempt.DisengagedIntensity);
    }

    private static HeadFixationSummaryDto Summarize(IEnumerable<HeadFixationAttemptDto> source, int incomplete)
    {
        var rows = source as IReadOnlyCollection<HeadFixationAttemptDto> ?? [.. source];
        var successes = rows.Count(r => r.Success);
        var reloads = rows.Where(r => r.Success && r.ReloadCount is not null).Select(r => r.ReloadCount!.Value).ToList();

        return new HeadFixationSummaryDto(
            AttemptCount: rows.Count,
            SuccessCount: successes,
            FailureCount: rows.Count - successes,
            SuccessRate: rows.Count == 0 ? null : (double)successes / rows.Count,
            TotalHeadFixedSeconds: rows.Sum(r => r.ElapsedSeconds),
            MeanHeadFixedSeconds: rows.Count == 0 ? null : rows.Average(r => r.ElapsedSeconds),
            LongestHeadFixedSeconds: rows.Count == 0 ? null : rows.Max(r => r.ElapsedSeconds),
            MeanReloadCount: reloads.Count == 0 ? null : reloads.Average(),
            IncompleteAttemptCount: incomplete);
    }

    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);
}
