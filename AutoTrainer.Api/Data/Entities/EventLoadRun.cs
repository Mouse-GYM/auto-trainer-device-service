namespace AutoTrainer.Api.Data.Entities;

// One row per EventFileLoader.LoadAsync call, however it ended, so a scheduled run can be presented later.
public class EventLoadRun : AuditableEntity
{
    public DateTime StartedAt { get; set; }
    public DateTime EndedAt { get; set; }

    // "job" or "endpoint".
    public string Caller { get; set; } = "";
    public DateOnly Day { get; set; }

    // "completed", "refused", "canceled" or "failed".
    public string Outcome { get; set; } = "";

    // The exception message for every outcome except completed.
    public string? Message { get; set; }

    public int Recorded { get; set; }
    public int Skipped { get; set; }
    public int Failed { get; set; }
    public int Conflicts { get; set; }
    public int Problems { get; set; }

    // The serialized EventLoadResult (JsonDefaults.CamelCase); null unless completed.
    public string? ResultJson { get; set; }
}
