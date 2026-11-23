using AutoTrainer.Api.Analysis;
using AutoTrainer.Api.Contracts;
using Xunit;

namespace AutoTrainer.Api.Tests.Analysis;

// Pure tests of the script-parity rules. Local time is UTC-7, so 2026-11-04 runs from 07:00Z to 07:00Z on the 5th,
// and the UTC times used here (16:00-18:00Z) are mid-morning local on the 4th.
public class HeadFixationAnalysisTests
{
    private static readonly TimeZoneInfo Zone =
        TimeZoneInfo.CreateCustomTimeZone("UTC-7", TimeSpan.FromHours(-7), "UTC-7", "UTC-7");

    private static readonly DateOnly Nov4 = new(2026, 11, 4);

    private static DateTime T(int hour, int minute, double second = 0, int day = 4) =>
        new DateTime(2026, 11, day, hour, minute, 0, DateTimeKind.Utc).AddSeconds(second);

    private static ClampAttemptRecord Attempt(DateTime engaged, DateTime? pre = null, DateTime? disengaged = null,
        string? session = "s1", DateTime? tone = null) =>
        new(session, engaged, 100, tone, tone is null ? null : 7000, tone is null ? null : 0.5,
            pre, pre is null ? null : 20, disengaged, disengaged is null ? null : 63);

    private static TrialTimingRecord Trial(int id, DateTime start, DateTime? captureEnd = null, DateTime? end = null,
        string session = "s1") => new(session, id, start, captureEnd, end);

    private static LocalDateRange Range(DateOnly start, DateOnly end)
    {
        Assert.True(LocalDateRange.TryCreate(start, end, out var range));
        return range;
    }

    private static HeadFixationReportDto Run(IEnumerable<ClampAttemptRecord> attempts,
        IEnumerable<TrialTimingRecord>? trials = null, DateOnly? start = null, DateOnly? end = null) =>
        HeadFixationAnalysis.Build(Range(start ?? Nov4, end ?? start ?? Nov4),
            [new AnimalHeadFixationSource("m", "Mouse", new HeadFixationSource([.. attempts], [.. trials ?? []]))],
            perAnimalSummaries: false, Zone);

    private static HeadFixationAttemptDto Single(IEnumerable<ClampAttemptRecord> attempts,
        IEnumerable<TrialTimingRecord>? trials = null) => Assert.Single(Run(attempts, trials).Attempts);

    [Fact]
    public void Success_EndsAtPreDisengage_AndCarriesTheStoredColumns()
    {
        var row = Single([Attempt(T(17, 0), pre: T(17, 4, 1), disengaged: T(17, 4, 15), tone: T(17, 4))]);

        Assert.True(row.Success);
        Assert.Equal(T(17, 0), row.StartTime);
        Assert.Equal(T(17, 4, 1), row.EndTime);
        Assert.Equal(241, row.ElapsedSeconds);
        Assert.Equal(T(17, 4, 15), row.DisengagedAt);
        Assert.Equal(255, row.TimeToDisengageSeconds);
        Assert.Equal(T(17, 4), row.ReleaseTonePlayedAt);
        Assert.Equal(7000, row.ReleaseToneFrequency);
        Assert.Equal(0.5, row.ReleaseToneDuration);
        Assert.Equal(100, row.EngagedIntensity);
        Assert.Equal(20, row.PreDisengageIntensity);
        Assert.Equal(63, row.DisengagedIntensity);
        Assert.Equal("m", row.AnimalIdentifier);
        Assert.Equal("Mouse", row.AnimalName);
        Assert.Equal("s1", row.SessionId);
        Assert.Equal(Nov4, row.Day);
    }

    [Fact]
    public void Failure_EndsAtDisengage_AndKeepsTheStartTrialAsEndTrial()
    {
        var row = Single(
            [Attempt(T(17, 0), disengaged: T(17, 0, 5))],
            [Trial(1, T(16, 59, 50), captureEnd: T(16, 59, 55)), Trial(2, T(17, 0, 2), captureEnd: T(17, 0, 4))]);

        Assert.False(row.Success);
        Assert.Equal(T(17, 0, 5), row.EndTime);
        Assert.Equal(0, row.ReloadCount);
        Assert.Equal(1, row.StartTrial!.TrialId);
        Assert.Equal(1, row.EndTrial!.TrialId);
        Assert.Equal(1, row.TrialCount);
        Assert.Equal(5, row.LongestTrialSeconds);
        Assert.Equal(1, row.LongestTrial!.TrialId);
    }

    [Fact]
    public void FailureWithNoTrial_HasZeroReloadsAndNoTrials()
    {
        var row = Single([Attempt(T(17, 0), disengaged: T(17, 0, 5))]);

        Assert.Equal(0, row.ReloadCount);
        Assert.Null(row.StartTrial);
        Assert.Null(row.EndTrial);
        Assert.Null(row.TrialCount);
        Assert.Null(row.LongestTrialSeconds);
        Assert.Null(row.LongestTrial);
    }

    [Fact]
    public void IncompleteAttempt_IsCountedButNotARow()
    {
        var report = HeadFixationAnalysis.Build(Range(Nov4, Nov4),
            [new AnimalHeadFixationSource("m", null, new HeadFixationSource([Attempt(T(17, 0))], []))],
            perAnimalSummaries: true, Zone);

        Assert.Empty(report.Attempts);
        Assert.Equal(1, report.Summary.IncompleteAttemptCount);
        Assert.Equal(0, report.Summary.AttemptCount);
        Assert.Equal(1, Assert.Single(report.Days).Summary.IncompleteAttemptCount);
        Assert.Equal(1, Assert.Single(report.Animals!).Summary.IncompleteAttemptCount);
    }

    [Fact]
    public void TrialStartingExactlyAtEngage_IsTheStartTrial()
    {
        var row = Single([Attempt(T(17, 0), disengaged: T(17, 0, 3))], [Trial(5, T(17, 0), captureEnd: T(17, 0, 2))]);

        Assert.Equal(5, row.StartTrial!.TrialId);
    }

    [Fact]
    public void BetweenTrials_TheEarlierTrialIsUsedEvenThoughItEnded()
    {
        var row = Single([Attempt(T(17, 0), disengaged: T(17, 0, 3))], [Trial(1, T(16, 50), captureEnd: T(16, 50, 5))]);

        Assert.Equal(1, row.StartTrial!.TrialId);
    }

    [Fact]
    public void SuccessStartingBeforeEveryTrial_HasOnlyAnEndTrial()
    {
        var row = Single(
            [Attempt(T(17, 0), pre: T(17, 4, 1), disengaged: T(17, 4, 15))],
            [Trial(1, T(17, 2), captureEnd: T(17, 2, 4))]);

        Assert.Null(row.StartTrial);
        Assert.Equal(1, row.EndTrial!.TrialId);
        Assert.Null(row.ReloadCount);
        Assert.Null(row.TrialCount);
        Assert.Null(row.LongestTrialSeconds);
        Assert.Null(row.LongestTrial);
    }

    [Fact]
    public void SuccessSpanningTrials_CountsReloads()
    {
        var row = Single(
            [Attempt(T(17, 0), pre: T(17, 4, 1), disengaged: T(17, 4, 15))],
            [
                Trial(1, T(16, 59, 58), captureEnd: T(17, 0, 2)),
                Trial(2, T(17, 1), captureEnd: T(17, 1, 4)),
                Trial(3, T(17, 2), captureEnd: T(17, 2, 4)),
                Trial(4, T(17, 3), captureEnd: T(17, 3, 4))
            ]);

        Assert.Equal(1, row.StartTrial!.TrialId);
        Assert.Equal(4, row.EndTrial!.TrialId);
        Assert.Equal(3, row.ReloadCount);
        Assert.Equal(4, row.TrialCount);
    }

    [Fact]
    public void Longest_IsTheMaximumInsideTheSpanOnly()
    {
        var row = Single(
            [Attempt(T(17, 0), pre: T(17, 4, 1), disengaged: T(17, 4, 15))],
            [
                Trial(1, T(16, 59, 58), captureEnd: T(17, 0, 2)),
                Trial(2, T(17, 1), captureEnd: T(17, 1, 10)),
                Trial(3, T(17, 6), captureEnd: T(17, 7))
            ]);

        Assert.Equal(2, row.LongestTrial!.TrialId);
        Assert.Equal(10, row.LongestTrialSeconds);
    }

    [Fact]
    public void Longest_PrefersCaptureEndedOverEnded()
    {
        var row = Single([Attempt(T(17, 0, 1), disengaged: T(17, 0, 2))],
            [Trial(1, T(17, 0), captureEnd: T(17, 0, 3), end: T(17, 0, 30))]);

        Assert.Equal(3, row.LongestTrialSeconds);
    }

    [Fact]
    public void Longest_FallsBackToEnded()
    {
        var row = Single([Attempt(T(17, 0, 1), disengaged: T(17, 0, 2))], [Trial(1, T(17, 0), end: T(17, 0, 7))]);

        Assert.Equal(7, row.LongestTrialSeconds);
    }

    [Fact]
    public void Longest_WithNoEnd_UsesTheNextTrialsStart()
    {
        var row = Single([Attempt(T(17, 0, 5), disengaged: T(17, 0, 6))],
            [Trial(1, T(17, 0)), Trial(2, T(17, 0, 20), captureEnd: T(17, 0, 21))]);

        Assert.Equal(1, row.LongestTrial!.TrialId);
        Assert.Equal(20, row.LongestTrialSeconds);
    }

    [Fact]
    public void Longest_LastTrialWithNoEnd_HasNoDuration()
    {
        var row = Single([Attempt(T(17, 0, 5), disengaged: T(17, 0, 6))], [Trial(1, T(17, 0))]);

        Assert.Equal(1, row.StartTrial!.TrialId);
        Assert.Null(row.LongestTrialSeconds);
        Assert.Null(row.LongestTrial);
    }

    [Fact]
    public void Longest_NegativeDuration_IsDroppedNotReplacedByTheFallback()
    {
        var row = Single([Attempt(T(17, 0, 5), disengaged: T(17, 0, 6))],
            [Trial(1, T(17, 0), captureEnd: T(16, 59)), Trial(2, T(17, 0, 30), captureEnd: T(17, 0, 31))]);

        Assert.Equal(1, row.StartTrial!.TrialId);
        Assert.Null(row.LongestTrialSeconds);
    }

    [Fact]
    public void Longest_TieKeepsTheEarlierTrial()
    {
        var row = Single(
            [Attempt(T(17, 0, 1), pre: T(17, 2), disengaged: T(17, 2, 10))],
            [Trial(1, T(17, 0), captureEnd: T(17, 0, 5)), Trial(2, T(17, 1), captureEnd: T(17, 1, 5))]);

        Assert.Equal(1, row.LongestTrial!.TrialId);
    }

    [Fact]
    public void Dedup_KeepsTheEarliestTrialPerDayAndNumber()
    {
        var row = Single(
            [Attempt(T(17, 0, 10), pre: T(17, 3), disengaged: T(17, 3, 10))],
            [
                Trial(7, T(17, 0), captureEnd: T(17, 0, 2), session: "a"),
                Trial(7, T(17, 1), captureEnd: T(17, 1, 9), session: "b"),
                Trial(8, T(17, 2), captureEnd: T(17, 2, 1), session: "b")
            ]);

        Assert.Equal("a", row.StartTrial!.SessionId);
        Assert.Equal(8, row.EndTrial!.TrialId);
        Assert.Equal(1, row.ReloadCount);
        Assert.Equal("a", row.LongestTrial!.SessionId);
        Assert.Equal(2, row.LongestTrialSeconds);
    }

    [Fact]
    public void Dedup_KeepsTheSameNumberOnDifferentDays()
    {
        var report = Run(
            [Attempt(T(17, 0, 10, day: 5), disengaged: T(17, 0, 12, day: 5))],
            [Trial(7, T(17, 0), captureEnd: T(17, 0, 2)), Trial(7, T(17, 0, day: 5), captureEnd: T(17, 0, 2, day: 5))],
            start: Nov4, end: new DateOnly(2026, 11, 5));

        var row = Assert.Single(report.Attempts);
        Assert.Equal(new DateOnly(2026, 11, 5), row.StartTrial!.Day);
    }

    [Theory]
    [InlineData(2.5, 2)]
    [InlineData(3.5, 4)]
    [InlineData(240.6, 241)]
    public void WholeSeconds_RoundsHalfToEven(double seconds, int expected) =>
        Assert.Equal(expected, HeadFixationAnalysis.WholeSeconds(TimeSpan.FromSeconds(seconds)));

    [Fact]
    public void AttemptAcrossMidnight_BelongsToItsStartDay()
    {
        // 23:59:00 local on the 4th to 00:03:01 local on the 5th.
        var engaged = new DateTime(2026, 11, 5, 6, 59, 0, DateTimeKind.Utc);
        var pre = new DateTime(2026, 11, 5, 7, 3, 1, DateTimeKind.Utc);

        var row = Single([Attempt(engaged, pre: pre, disengaged: pre.AddSeconds(14))],
            [Trial(1, engaged.AddMinutes(-1), captureEnd: engaged.AddSeconds(-50))]);

        Assert.Equal(241, row.ElapsedSeconds);
        Assert.Equal(Nov4, row.Day);
        Assert.Equal(1, row.EndTrial!.TrialId);
    }

    [Fact]
    public void Days_AreZeroFilledAcrossTheRange()
    {
        var report = Run(
            [Attempt(new DateTime(2026, 11, 5, 5, 0, 0, DateTimeKind.Utc), pre: new DateTime(2026, 11, 5, 5, 4, 1,
                DateTimeKind.Utc), disengaged: new DateTime(2026, 11, 5, 5, 4, 15, DateTimeKind.Utc))],
            start: new DateOnly(2026, 11, 3), end: new DateOnly(2026, 11, 5));

        Assert.Equal([new DateOnly(2026, 11, 3), Nov4, new DateOnly(2026, 11, 5)], report.Days.Select(d => d.Day));
        Assert.Equal(1, report.Days[1].Summary.AttemptCount);

        foreach (var empty in new[] { report.Days[0], report.Days[2] })
        {
            Assert.Equal(new HeadFixationSummaryDto(0, 0, 0, null, 0, null, null, null, 0), empty.Summary);
        }
    }

    [Fact]
    public void Summary_CountsRatesAndMeans()
    {
        var report = Run(
            [
                Attempt(T(16, 1), pre: T(16, 5, 1), disengaged: T(16, 5, 10)),     // reload 0
                Attempt(T(16, 5, 30), pre: T(16, 25), disengaged: T(16, 25, 5)),  // reload 2
                Attempt(T(15, 50), pre: T(15, 54, 1), disengaged: T(15, 54, 9)),   // before every trial: null reload
                Attempt(T(16, 30), disengaged: T(16, 30, 3))                        // failure
            ],
            [
                Trial(1, T(16, 0), captureEnd: T(16, 0, 4)),
                Trial(2, T(16, 10), captureEnd: T(16, 10, 4)),
                Trial(3, T(16, 20), captureEnd: T(16, 20, 4))
            ]);

        Assert.Equal(new int?[] { null, 0, 2, 0 }, report.Attempts.Select(a => a.ReloadCount));

        var s = report.Summary;
        Assert.Equal(4, s.AttemptCount);
        Assert.Equal(3, s.SuccessCount);
        Assert.Equal(1, s.FailureCount);
        Assert.Equal(0.75, s.SuccessRate);
        Assert.Equal(241 + 1170 + 241 + 3, s.TotalHeadFixedSeconds);
        Assert.Equal((241 + 1170 + 241 + 3) / 4.0, s.MeanHeadFixedSeconds);
        Assert.Equal(1170, s.LongestHeadFixedSeconds);
        Assert.Equal(1.0, s.MeanReloadCount);
        Assert.Equal(0, s.IncompleteAttemptCount);
    }

    [Fact]
    public void MultipleAnimals_UseTheirOwnTrials_AndInterleaveByStartTime()
    {
        AnimalHeadFixationSource Animal(string id, ClampAttemptRecord[] attempts, TrialTimingRecord[] trials) =>
            new(id, id.ToUpperInvariant(), new HeadFixationSource(attempts, trials));

        var animals = new[]
        {
            Animal("b", [Attempt(T(17, 0), disengaged: T(17, 0, 3))], [Trial(5, T(16, 59, 30), captureEnd: T(16, 59, 31))]),
            Animal("a", [Attempt(T(17, 0), disengaged: T(17, 0, 3))], [Trial(1, T(16, 59), captureEnd: T(16, 59, 2))]),
            Animal("c", [Attempt(T(16, 0))], []),
            Animal("d", [], [])
        };

        var report = HeadFixationAnalysis.Build(Range(Nov4, Nov4), animals, perAnimalSummaries: true, Zone);

        Assert.Equal(["a", "b"], report.Attempts.Select(a => a.AnimalIdentifier));
        Assert.Equal(1, report.Attempts[0].StartTrial!.TrialId);
        Assert.Equal(5, report.Attempts[1].StartTrial!.TrialId);
        Assert.Equal(["b", "a", "c"], report.Animals!.Select(a => a.AnimalIdentifier));
        Assert.Equal("C", report.Animals![2].AnimalName);
        Assert.Equal(1, report.Animals![2].Summary.IncompleteAttemptCount);

        Assert.Null(HeadFixationAnalysis.Build(Range(Nov4, Nov4), animals, perAnimalSummaries: false, Zone).Animals);
    }

    [Fact]
    public void NoAnimals_GivesTheEmptyShape()
    {
        var range = Range(Nov4, new DateOnly(2026, 11, 5));

        var all = HeadFixationAnalysis.Build(range, [], perAnimalSummaries: true, Zone);
        var single = HeadFixationAnalysis.Build(range, [], perAnimalSummaries: false, Zone);

        Assert.Empty(all.Attempts);
        Assert.Equal(new HeadFixationSummaryDto(0, 0, 0, null, 0, null, null, null, 0), all.Summary);
        Assert.Equal(2, all.Days.Count);
        Assert.Empty(all.Animals!);
        Assert.Null(single.Animals);
        Assert.Equal(Nov4, all.Start);
        Assert.Equal(new DateOnly(2026, 11, 5), all.End);
    }
}
