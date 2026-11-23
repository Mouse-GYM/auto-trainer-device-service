namespace AutoTrainer.Api.Contracts;

// GET /reports/head-fixation: FindTrials.py's "Head fixationV2" table plus summaries.
//
// Durations are whole seconds, rounded half-to-even as the script's Python round() does. SuccessRate is a 0-1
// fraction. An empty bucket has zero counts and total, and null SuccessRate, means and longest. Animals is set only
// for animal=all.
public sealed record HeadFixationReportDto(DateOnly Start, DateOnly End,
    IReadOnlyList<HeadFixationAttemptDto> Attempts, HeadFixationSummaryDto Summary,
    IReadOnlyList<HeadFixationDayDto> Days, IReadOnlyList<HeadFixationAnimalDto>? Animals);

// EndTime is PreDisengagedAt on a success and DisengagedAt on a failure, so ElapsedSeconds excludes the release
// phase; TimeToDisengageSeconds includes it.
public sealed record HeadFixationAttemptDto(
    string AnimalIdentifier, string? AnimalName, string? SessionId, DateOnly Day,
    DateTime StartTime, DateTime EndTime, int ElapsedSeconds, bool Success, int? ReloadCount,
    HeadFixationTrialRefDto? StartTrial, HeadFixationTrialRefDto? EndTrial,
    int? LongestTrialSeconds, HeadFixationTrialRefDto? LongestTrial,
    int? TrialCount, DateTime DisengagedAt, int TimeToDisengageSeconds, DateTime? PreDisengagedAt,
    DateTime? ReleaseTonePlayedAt, double? ReleaseToneFrequency, double? ReleaseToneDuration,
    double? EngagedIntensity, double? PreDisengageIntensity, double? DisengagedIntensity);

// Day is the trial's local start date: with TrialId it makes the script's "MM_dd trialNNN" label.
public sealed record HeadFixationTrialRefDto(string SessionId, int TrialId, DateOnly Day);

public sealed record HeadFixationSummaryDto(int AttemptCount, int SuccessCount, int FailureCount,
    double? SuccessRate, int TotalHeadFixedSeconds, double? MeanHeadFixedSeconds, int? LongestHeadFixedSeconds,
    double? MeanReloadCount, int IncompleteAttemptCount);

public sealed record HeadFixationDayDto(DateOnly Day, HeadFixationSummaryDto Summary);

public sealed record HeadFixationAnimalDto(string AnimalIdentifier, string? AnimalName,
    HeadFixationSummaryDto Summary);
