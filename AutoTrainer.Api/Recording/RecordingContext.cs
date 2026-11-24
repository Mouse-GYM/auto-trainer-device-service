using AutoTrainer.Api.Data;

namespace AutoTrainer.Api.Recording;

// The context an event is recorded under. SessionKnown separates "no session in progress" (known, SessionId
// null) from "not yet known". CurrentAttempt is the identity of the Engaged that opened the current
// (animal, session) pair's open auto-clamp attempt.
public sealed record RecordingContext(string? AnimalIdentifier, string? SessionId, bool SessionKnown,
    DateOnly? AttributionDay, EventIdentity? CurrentAttempt);
