namespace AutoTrainer.Api.Contracts;

// A persisted IntertrialResult row, as GET /intertrial-results returns it. ObservedAt is the row's CreatedAt,
// which the result shares exactly with its reach rows (one SaveChanges stamps them all), so the same `within`
// selects the results behind the rows /raw-reaches and /hand-reaches return.
//
// SessionId/TrialId are the device's identifiers, as on IntertrialResultDto -- not the trial's row key, which
// is what ReachEventDto.TrialId carries. The reach lists are not repeated here; they come from the reach
// endpoints.
//
// RhMaxVpList has one [x, y, z] offset per MISSED/DROPPED raw reach of the trial, in reach order, each null
// when that reach's max frame is unknown.
public sealed record IntertrialResultRecordDto(int Id, DateTime ObservedAt, string SessionId, int TrialId,
    string? BatchId, int FoodConsumed, int SuccessfulReaches, int TotalReaches,
    IReadOnlyList<IReadOnlyList<double>?>? RhMaxVpList);
