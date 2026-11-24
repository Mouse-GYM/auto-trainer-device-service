using AutoTrainer.Api.ApiTypes;

namespace AutoTrainer.Api.Data.Entities;

// (OccurredAt, EventIndex) is the producer event's identity, so a replayed event is recognized; OccurredAt is the
// event time every reader uses, and CreatedAt remains the insert time.
public class DetectorHistory : SoftDeleteEntity
{
    public ApiDetectorKind DetectorId { get; set; }
    public bool IsActive { get; set; }
    public bool IsEnabled { get; set; }

    public DateTime OccurredAt { get; set; }
    public long EventIndex { get; set; }
}
