namespace AutoTrainer.Api.Data.Entities;

// One auto-clamp (head fixation) attempt, built from the four AutoClamp* lifecycle events. None of them carries a
// session_id or trial_id: SessionId is the device's best-fit in-progress session (null when unknown), and the
// trials an attempt spans are derived from timestamps by consumers.
//
// Every event column is nullable: the service can start mid-attempt and see only the closing events. Success is
// not stored -- an attempt succeeded when it reached pre-disengage before disengaging.
//
// (OccurredAt, EventIndex) identifies the event that opened the attempt: its autoClampEngaged or, for an attempt
// whose Engaged was never seen, the first of its events. CreatedAt remains the insert time.
public class AutoClampAttempt : SoftDeleteEntity
{
    public int? SessionId { get; set; }
    public Session? Session { get; set; }

    public DateTime OccurredAt { get; set; }
    public long EventIndex { get; set; }

    public DateTime? EngagedAt { get; set; }
    public double? EngagedIntensity { get; set; }

    // Hz and seconds, as the producer sends them.
    public DateTime? ReleaseTonePlayedAt { get; set; }
    public double? ReleaseToneFrequency { get; set; }
    public double? ReleaseToneDuration { get; set; }

    public DateTime? PreDisengagedAt { get; set; }
    public double? PreDisengageIntensity { get; set; }

    public DateTime? DisengagedAt { get; set; }
    public double? DisengagedIntensity { get; set; }
}
