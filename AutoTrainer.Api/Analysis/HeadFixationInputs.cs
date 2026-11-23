namespace AutoTrainer.Api.Analysis;

// One AutoClampAttempt row whose EngagedAt is inside the report window, complete or not. EngagedAt is required
// because the window is on it: a partial row (closing event with no open attempt) never reaches the analysis.
public sealed record ClampAttemptRecord(string? SessionId, DateTime EngagedAt, double? EngagedIntensity,
    DateTime? ReleaseTonePlayedAt, double? ReleaseToneFrequency, double? ReleaseToneDuration,
    DateTime? PreDisengagedAt, double? PreDisengageIntensity, DateTime? DisengagedAt, double? DisengagedIntensity);

// One trial that started inside the report window. A trial with no start cannot be placed on the timeline.
public sealed record TrialTimingRecord(string SessionId, int Identifier, DateTime StartedAt,
    DateTime? CaptureEndedAt, DateTime? EndedAt);

public sealed record HeadFixationSource(IReadOnlyList<ClampAttemptRecord> Attempts,
    IReadOnlyList<TrialTimingRecord> Trials)
{
    public static readonly HeadFixationSource Empty = new([], []);
}

public sealed record AnimalHeadFixationSource(string Identifier, string? Name, HeadFixationSource Source);
