namespace AutoTrainer.Api.Data;

// Identifies one producer event across producer restarts: its time (UTC, millisecond precision, from EventTime)
// plus ApiEvent.Index (time.perf_counter_ns()). Neither alone is unique; the pair is.
public readonly record struct EventIdentity(DateTime OccurredAt, long EventIndex);
