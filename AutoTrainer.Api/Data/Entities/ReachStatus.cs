using AutoTrainer.Api.Data.Stores;

namespace AutoTrainer.Api.Data.Entities;

// Snapshots of ApiReachStatus taken from systemStatus messages and *CountChanged events, appended only when the
// value changes. (OccurredAt, EventIndex) is the producer event's identity; OccurredAt is the event time, and
// CreatedAt remains the insert time.
//
// The four counts are deliberately duplicated rather than pulled into a shared base class: a mapped base
// would make EF build a TPH hierarchy (one table plus a Discriminator column) instead of two tables.

public class ReachStatusTotal : SoftDeleteEntity
{
    public int PelletsPresented { get; set; }
    public int PelletsConsumed { get; set; }
    public int Reaches { get; set; }
    public int SuccessfulReaches { get; set; }

    public DateTime OccurredAt { get; set; }
    public long EventIndex { get; set; }

    // The column a count-change event set; the other columns were carried forward from the snapshot before it.
    // Null for a full systemStatus snapshot, which restates every column. A historical insert uses it to
    // recompute the carried-forward rows after it.
    public ReachCountField? ChangedField { get; set; }
}

public class ReachStatusDay : SoftDeleteEntity
{
    public int PelletsPresented { get; set; }
    public int PelletsConsumed { get; set; }
    public int Reaches { get; set; }
    public int SuccessfulReaches { get; set; }

    // The day these counts belong to, parsed from the final component of ApiProjectStatus.DayPath.
    // Without it, a rollover to zeros is indistinguishable from a genuine zero row.
    public DateOnly? Day { get; set; }

    public DateTime OccurredAt { get; set; }
    public long EventIndex { get; set; }

    // See ReachStatusTotal.ChangedField.
    public ReachCountField? ChangedField { get; set; }
}
