namespace AutoTrainer.Api.Data.Entities;

// Append-only history: a new row per animalSelected/animalUpdated event. (OccurredAt, EventIndex) is the producer
// event's identity; OccurredAt is the event time, and CreatedAt remains the insert time.
public class AnimalHistory : SoftDeleteEntity
{
    public string Identifier { get; set; } = "";
    public string Name { get; set; } = "";
    public double DcsSendX { get; set; }
    public double DcsSendY { get; set; }
    public double DcsSendZ { get; set; }
    public double? TargetYLimit { get; set; }

    public DateTime OccurredAt { get; set; }
    public long EventIndex { get; set; }
}
