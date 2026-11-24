namespace AutoTrainer.Api.Data.Entities;

// The intertrial analysis of one trial, from ApiEventKind.IntertrialResponse. TrialId is its only link
// upward: the session is reached through the trial, and so is the batch (via the trial's optional
// BatchAnalysis) -- the rule RawReachEvent's own comment states.
//
// One-to-one with Trial, so TrialId carries a UNIQUE index. (OccurredAt, EventIndex) identifies the
// intertrialResponse the result came from. A repeat of that same response changes nothing; a response later in
// event order replaces the result, and an earlier one is ignored. The replaced result is HARD deleted first,
// because the unique index counts soft-deleted rows and a tombstone would block the replacement. See
// AnimalDataStore.ReplaceIntertrialResultAsync.
public class IntertrialResult : SoftDeleteEntity
{
    public int TrialId { get; set; }

    [JsonIgnore]
    public Trial? Trial { get; set; }

    public DateTime OccurredAt { get; set; }
    public long EventIndex { get; set; }

    // Right-hand max-reach vantage points, each [x, y, z] or null. Stored as a JSON TEXT column through a value
    // converter (see AnimalDbContext), so it is not queryable in SQL.
    public IReadOnlyList<IReadOnlyList<double>?>? RhMaxVpList { get; set; }

    public int FoodConsumed { get; set; }
    public int SuccessfulReaches { get; set; }
    public int TotalReaches { get; set; }

    public ICollection<RawReachEvent> RawReachEvents { get; set; } = [];
    public ICollection<HandReachEvent> HandReachEvents { get; set; } = [];
    public ICollection<OtherReachEvent> OtherReachEvents { get; set; } = [];
}
