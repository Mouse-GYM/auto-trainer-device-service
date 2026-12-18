namespace AutoTrainer.Api.Contracts;

// What the autoclamp evasion rule (AutoClampEvasionRule) says about a trial that has an analysis result. Confirmed:
// food was consumed while autoclamp was enabled and never engaged. Undetermined: the same, except that whether
// autoclamp was enabled is unknown. Serialized as its number.
public enum AutoClampEvasion
{
    None = 0,
    Confirmed = 1,
    Undetermined = 2
}

// AutoClampEvasionCount and AutoClampUndeterminedCount are the session's trials with that verdict, and null when none
// of its trials has an analysis result to judge. AutoClampAttemptCount is the attempts linked to the session; it is
// for display only, since the rule matches attempts to trials by time and the link can be missing.
public sealed record SessionSummaryDto(string Identifier, DateTime? StartedAt, DateTime? EndedAt,
    bool? IsAnalysisDeferred, int? CaptureTrialCount, int? AnalysisTrialCount, int? FailedTrialCount,
    int? AutoClampEvasionCount, int? AutoClampUndeterminedCount, int AutoClampAttemptCount);

// Children are null unless requested via expand.
public sealed record SessionDetailDto(string Identifier, DateTime? StartedAt, DateTime? EndedAt,
    bool? IsAnalysisDeferred, int? CaptureTrialCount, int? AnalysisTrialCount, int? FailedTrialCount,
    int? AutoClampEvasionCount, int? AutoClampUndeterminedCount, int AutoClampAttemptCount,
    IReadOnlyList<TrialDto>? Trials, IReadOnlyList<BatchAnalysisDto>? Batches);

// Carries the full trial column set so one type serves both the trials list and the single-trial detail.
// BatchId is the batch's string Identifier (not the raw FK).
//
// RightHandReachEventCount is the count that answers "how many reaches did this trial have": hand events whose
// method is right_hand, a subset of HandReachEventCount. All four counts are always present and are zero for a
// trial that was never analysed; the intertrial scalars below are null in that case.
//
// RightHandReaches is those same rows, and the trial's only reach list -- null means "not expanded", and it is
// non-null (empty rather than null when there is nothing to return, including for a trial with no
// IntertrialResult at all) on the expand paths, trials/{trialId}?expand=rightHandReaches and
// sessions/{id}?expand=trials.rightHandReaches. Raw and non-right-hand rows are not reachable from a trial;
// they come from /raw-reaches, /hand-reaches and /other-reaches.
//
// IntertrialPelletShift is passed through as the raw JSON string, matching how it is stored.
//
// AutoClampEnabled is null when unknown. AutoClampEvasion is null when the trial has no analysis result to judge.
public sealed record TrialDto(int Identifier, string? BatchId, string? Reason, string? Result,
    DateTime? StartedAt, DateTime? PelletPresentedAt, DateTime? PelletSeenAt, DateTime? AnimalSeenAt,
    DateTime? RightHandSeenAt, DateTime? CaptureEndedAt, DateTime? EndedAt,
    DateTime? IntertrialSegmentationBeginAt, DateTime? IntertrialSegmentationEndAt,
    string? IntertrialSegmentationError, DateTime? IntertrialSegmentationSaveAt,
    string? IntertrialSegmentationSaveLocation, string? IntertrialSegmentationSaveError,
    DateTime? IntertrialDetectionBeginAt, DateTime? IntertrialDetectionEndAt,
    string? IntertrialDetectionError, DateTime? IntertrialDetectionSaveAt,
    string? IntertrialDetectionSaveLocation, string? IntertrialDetectionSaveError,
    string? IntertrialPelletShift, int RightHandReachEventCount, int RawReachEventCount,
    int HandReachEventCount, int OtherReachEventCount,
    int? FoodConsumed, int? SuccessfulReaches, int? TotalReaches,
    IReadOnlyList<IReadOnlyList<double>?>? RhMaxVpList,
    bool? AutoClampEnabled, bool AutoClampEngaged, AutoClampEvasion? AutoClampEvasion,
    IReadOnlyList<ReachEventDto>? RightHandReaches);

public sealed record BatchAnalysisDto(string Identifier, DateTime? StartedAt, DateTime? EndedAt,
    int? AnalysisTrialCount, int? FailedTrialCount);
