using AutoTrainer.Api.ApiTypes;
using AutoTrainer.Api.Data;

namespace AutoTrainer.Api.EventFiles;

// Caller is "job" or "endpoint" (the command line reaches the loader through the endpoint).
public sealed record EventLoadRequest(DateOnly Day, string Caller = "job");

// Recorded includes events already present; Skipped includes rows outside the day's session scope.
public readonly record struct EventKindCounts(int Recorded, int Skipped, int Failed, int Conflicts);

public enum EventLoadProblemKind
{
    UnreadableRow,
    UnknownKind,
    EventIdMismatch,
    InvalidTime,
    AmbiguousTime,
    UnreadablePayload,
    FileUnreadable
}

// Line 0 means the whole file (it could not be opened).
public sealed record EventLoadProblem(EventLoadProblemKind Kind, string File, int Line, ApiEventKind? EventKind,
    string Message);

public sealed record EventConflict(string File, int Line, ApiEventKind EventKind, EventIdentity Identity,
    string Animal, string Detail);

// FilesRead includes the next day's files the load read to close sessions open at midnight. Every type here
// serializes with JsonDefaults.CamelCase, which is what EventLoadRun.ResultJson stores and the command reads.
public sealed record EventLoadResult(DateOnly Day, string DeviceId, string DeviceDirectory,
    IReadOnlyList<string> FilesRead, IReadOnlyList<int> MissingHours,
    IReadOnlyDictionary<ApiEventKind, EventKindCounts> Kinds, int UnreadableRows,
    IReadOnlyList<EventLoadProblem> Problems, IReadOnlyList<EventConflict> Conflicts,
    IReadOnlyList<string> UnclosedSessions, bool TimeZoneVerified);

// The load could not run, or was refused (the current day or later); nothing, or nothing further, was written.
public sealed class EventLoadException(string message) : Exception(message);
