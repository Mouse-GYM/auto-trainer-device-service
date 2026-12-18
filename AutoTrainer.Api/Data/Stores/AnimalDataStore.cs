using System.Collections.Concurrent;
using System.Linq.Expressions;
using AutoTrainer.Api.Analysis;
using AutoTrainer.Api.ApiTypes;
using AutoTrainer.Api.Contracts;
using AutoTrainer.Api.Endpoints;
using Entities = AutoTrainer.Api.Data.Entities;

namespace AutoTrainer.Api.Data.Stores;

// Keys plus every scalar a trial-scoped event can carry. The store owns the kind -> column map.
public sealed record TrialEventValues(string SessionId, int TrialId, string? BatchId, DateTime When)
{
    public string? Reason { get; init; }
    public string? Result { get; init; }
    public string? Error { get; init; }
    public string? Location { get; init; }
    public string? PelletShiftJson { get; init; }

    // Set on TrialStarted and TrialCaptureEnded only: whether autoclamp has been enabled during the trial so far,
    // null when unknown.
    public bool? AutoClampEnabled { get; init; }
}

// Every scalar an auto-clamp event can carry. None of the four events carries a session_id: SessionId is the
// recording context's in-progress session, null when there is none or it is unknown. SessionKnown separates the
// two: a known session (null included) corrects an existing attempt's session, an unknown one leaves it. Attempt
// is the identity of the Engaged that opened the context's current attempt, when one was seen.
public sealed record AutoClampEventValues(string? SessionId, EventIdentity Event)
{
    public DateTime When => Event.OccurredAt;
    public EventIdentity? Attempt { get; init; }
    public bool SessionKnown { get; init; }
    public double? Intensity { get; init; }
    public double? Frequency { get; init; }
    public double? Duration { get; init; }
}

// Trials-by-session query filters. AnalysisPerformed is defined as: Result present and not capture_only (see
// GetTrialsAsync).
public readonly record struct TrialFilter(bool? AnalysisPerformed);

// Session list/count filters. All are optional and combine with AND. Since is on FirstEventAt, the earliest event time (null = no window).
//
// The four Require*Trial flags and AutoClampEvasion constrain a SINGLE trial: with several set, the session must
// contain at least one trial satisfying all of them at once, not one trial per condition. RequireReachesTrial means
// at least one right-hand hand reach, the same rows TrialDto.RightHandReachEventCount counts. False or null means "no
// constraint", never "must lack".
//
// RequireAnalyzedTrials tests the session-level AnalysisTrialCount reported by the session-ended event, so a
// session that never ended (null count) does not match. LongerThanSeconds is strict (EndedAt - StartedAt > value)
// and drops any session missing either timestamp.
public readonly record struct SessionFilter(
    DateTime? Since = null,
    bool? IsAnalysisDeferred = null,
    bool RequirePelletSeenTrial = false,
    bool RequireAnimalSeenTrial = false,
    bool RequireRightHandSeenTrial = false,
    bool RequireReachesTrial = false,
    bool RequireAnalyzedTrials = false,
    double? LongerThanSeconds = null,
    AutoClampEvasion? AutoClampEvasion = null)
{
    public bool RequiresQualifyingTrial =>
        RequirePelletSeenTrial || RequireAnimalSeenTrial || RequireRightHandSeenTrial || RequireReachesTrial
        || AutoClampEvasion is not null;
}

// Sort fields the trials-by-session queries understand (both the /trials list and the session expand=trials
// path). Only `identifier` is supported today; the shared `sort` convention (see SortRequest) and default
// order are otherwise the same as every other list endpoint.
public static class TrialSort
{
    public const string Identifier = "identifier";

    // A blank/absent sort keeps the default order, so it's always supported; otherwise the field must be known.
    public static bool IsSupported(SortRequest sort) => !sort.HasSort || sort.Is(Identifier);

    // Applies the trial order: the requested field, else the default (newest started first). Identifier is unique
    // within a session, so the Id tiebreaker just keeps paging deterministic.
    public static IOrderedQueryable<Entities.Trial> Apply(IQueryable<Entities.Trial> q, SortRequest sort) =>
        sort.Is(Identifier)
            ? (sort.Descending ? q.OrderByDescending(t => t.Identifier) : q.OrderBy(t => t.Identifier)).ThenBy(t => t.Id)
            : q.OrderByDescending(t => t.StartedAt).ThenByDescending(t => t.Id);
}

// Which of the two reach-status tables a single-column count-change event targets, and which column. The
// CountChanged events (ReachStatusTotal) and their Day counterparts (ReachStatusDay) each carry the new
// absolute value for exactly one of these columns.
public enum ReachCountScope { Total, Day }

public enum ReachCountField { PelletsPresented, PelletsConsumed, Reaches, SuccessfulReaches }

// The running 5-day reach-status total (Animal.ReachStatus5Day): the sum of the latest row per calendar day
// over the fixed window [CurrentDay-4, CurrentDay] of the day table. It is split so the frequently-changing
// current day can be updated in memory without re-summing the earlier four days — Total = PriorFourSum +
// CurrentDayCounts. CurrentDay is the DayPath day the window is anchored on, null when the day table is empty.
public readonly record struct FiveDayReachStatus(
    DateOnly? CurrentDay, ApiReachStatus PriorFourSum, ApiReachStatus CurrentDayCounts)
{
    public ApiReachStatus Total => Add(PriorFourSum, CurrentDayCounts);

    public static ApiReachStatus Add(ApiReachStatus a, ApiReachStatus b) => new()
    {
        PelletsPresented = a.PelletsPresented + b.PelletsPresented,
        PelletsConsumed = a.PelletsConsumed + b.PelletsConsumed,
        Reaches = a.Reaches + b.Reaches,
        SuccessfulReaches = a.SuccessfulReaches + b.SuccessfulReaches
    };
}

public interface IAnimalDataStore
{
    // Every write records one event. It returns a conflict when the event is already stored with different
    // content, and then changes nothing; derived values (carried-forward counts, an attempt's session, a row's
    // day, a session's FirstEventAt) are corrected to what chronological ingestion gives.
    Task<bool> EnsureAnimalDatabaseAsync(string identifier, CancellationToken ct = default);

    Task<WriteResult> AddAnimalHistoryAsync(ApiAnimalStatus status, EventIdentity evt, CancellationToken ct = default);

    Task<WriteResult> ApplySessionStartedAsync(string identifier, string sessionId, DateTime when,
        bool isAnalysisDeferred, CancellationToken ct = default);

    // Applies the session-ended columns and returns the updated session's scalar summary. Summary is null only
    // when the database can't be ensured.
    Task<(SessionSummaryDto? Summary, string? Conflict)> ApplySessionEndedAsync(string identifier, string sessionId,
        DateTime when, int captureTrialCount, int analysisTrialCount, int failedTrialCount,
        CancellationToken ct = default);

    Task<WriteResult> ApplyBatchAnalysisStartedAsync(string identifier, string sessionId, string batchId,
        DateTime when, int analysisTrialCount, CancellationToken ct = default);

    Task<WriteResult> ApplyBatchAnalysisEndedAsync(string identifier, string sessionId, string batchId,
        DateTime when, int analysisTrialCount, int failedTrialCount, CancellationToken ct = default);

    Task<WriteResult> ApplyTrialEventAsync(string identifier, ApiEventKind kind, TrialEventValues values,
        CancellationToken ct = default);

    // AutoClampEngaged finds or creates the attempt it identifies. A closing event goes to the attempt its key
    // names (merging a partial attempt live built from the same closing events), or with no key to the attempt
    // open at its position; with none it starts a partial attempt rather than being dropped.
    Task<WriteResult> ApplyAutoClampEventAsync(string identifier, ApiEventKind kind, AutoClampEventValues values,
        CancellationToken ct = default);

    // Writes the trial's whole intertrial analysis: the result row plus its three reach lists. A response later
    // in event order replaces the previous result outright (see the implementation for why that delete is hard
    // rather than soft); the same response again, or an earlier one, changes nothing.
    Task<WriteResult> ReplaceIntertrialResultAsync(string identifier, string sessionId, int trialId, string? batchId,
        IntertrialResponse responseData, EventIdentity evt, CancellationToken ct = default);

    Task<WriteResult> AddReachStatusIfChangedAsync(string identifier, ApiReachStatus total, ApiReachStatus day,
        DateOnly? dayValue, EventIdentity evt, CancellationToken ct = default);

    // A single-column update to one of the reach-status tables (a *CountChanged event). `count` is the new
    // absolute value for that column; the row's other counts are carried forward from the row before the event.
    // For Day scope, `day` is the attribution day (the newer of the latest DayPath and DayStarted days) — a change
    // in it is a rollover, so the new day's other columns start at zero instead of carrying forward. Ignored for
    // Total scope.
    Task<WriteResult> ApplyReachCountChangeAsync(string identifier, ReachCountScope scope, ReachCountField field,
        int count, DateOnly? day, EventIdentity evt, CancellationToken ct = default);

    // --- Read side (REST query API) -----------------------------------------------------------------
    // All reads follow read-without-create: an animal with no database yet simply has no data (empty/absent),
    // and the read never migrates or creates the database.

    Task<PagedResult<ReachEventDto>> GetRawReachEventsAsync(string identifier, DateTime since, int[] methods,
        int[] outcomes, PageRequest page, CancellationToken ct = default);

    Task<int> CountRawReachEventsAsync(string identifier, DateTime since, int[] methods, int[] outcomes,
        CancellationToken ct = default);

    Task<PagedResult<ReachEventDto>> GetHandReachEventsAsync(string identifier, DateTime since, int[] methods,
        int[] outcomes, PageRequest page, CancellationToken ct = default);

    Task<int> CountHandReachEventsAsync(string identifier, DateTime since, int[] methods, int[] outcomes,
        CancellationToken ct = default);

    Task<PagedResult<ReachEventDto>> GetOtherReachEventsAsync(string identifier, DateTime since, int[] methods,
        int[] outcomes, PageRequest page, CancellationToken ct = default);

    Task<int> CountOtherReachEventsAsync(string identifier, DateTime since, int[] methods, int[] outcomes,
        CancellationToken ct = default);

    Task<PagedResult<IntertrialResultRecordDto>> GetIntertrialResultsAsync(string identifier, DateTime since,
        PageRequest page, CancellationToken ct = default);

    Task<int> CountIntertrialResultsAsync(string identifier, DateTime since, CancellationToken ct = default);

    Task<PagedResult<SessionSummaryDto>> GetSessionsAsync(string identifier, SessionFilter filter,
        PageRequest page, CancellationToken ct = default);

    Task<int> CountSessionsAsync(string identifier, SessionFilter filter, CancellationToken ct = default);

    Task<SessionDetailDto?> GetSessionAsync(string identifier, string sessionId, SessionExpand expand,
        SortRequest trialSort, CancellationToken ct = default);

    Task<PagedResult<TrialDto>> GetTrialsAsync(string identifier, string sessionId, TrialFilter filter,
        SortRequest sort, PageRequest page, CancellationToken ct = default);

    Task<int> CountTrialsAsync(string identifier, string sessionId, TrialFilter filter,
        CancellationToken ct = default);

    Task<TrialDto?> GetTrialAsync(string identifier, string sessionId, int trialId,
        bool expandRightHandReaches, CancellationToken ct = default);

    Task<PagedResult<BatchAnalysisDto>> GetBatchesAsync(string identifier, string sessionId, PageRequest page,
        CancellationToken ct = default);

    // Every attempt with EngagedAt in [fromUtc, toUtc), complete or not, and every trial with StartedAt in the same
    // window, for the head-fixation report.
    Task<HeadFixationSource> GetHeadFixationSourceAsync(string identifier, DateTime fromUtc, DateTime toUtc,
        CancellationToken ct = default);

    Task<AnimalDetailDto?> GetAnimalDetailAsync(string identifier, CancellationToken ct = default);

    // The most recent Total row and the most recent Day row for `deviceDay` (null day -> no day portion). Reach
    // columns only. Portions are null when the row is absent; never throws for a missing database.
    Task<AnimalReachStatusDto> GetReachStatusAsync(string identifier, DateOnly? deviceDay,
        CancellationToken ct = default);

    // Seeds the running 5-day reach total from the day table: the latest row per calendar day over the fixed
    // window [anchor-4, anchor], where anchor is `anchorDay` or, when null, the most recent stored day. Days
    // with no row contribute nothing. Read only — used on animal selection (anchor null) and a day rollover.
    Task<FiveDayReachStatus> LoadFiveDayReachStatusAsync(string identifier, DateOnly? anchorDay,
        CancellationToken ct = default);
}

public partial class AnimalDataStore(IAnimalDbContextFactory factory, ISqliteStorage storage, IDeviceDataStore deviceStore, ILogger<AnimalDataStore> logger) : IAnimalDataStore
{
    private readonly ILogger<AnimalDataStore> _logger = logger;

    private readonly ConcurrentDictionary<string, bool> _initialized = new();

    // A historical load and live ingestion write in the same process. Each write's identity check, baseline read
    // and repair must not interleave with another write for the same animal, so every public write holds the
    // animal's gate for its whole body. SemaphoreSlim is not reentrant: inside a gate only
    // EnsureAnimalDatabaseCoreAsync may be called, never the gated public EnsureAnimalDatabaseAsync.
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _writeGates = new();

    private async Task<T> WriteAsync<T>(string identifier, Func<Task<T>> write, CancellationToken ct)
    {
        var gate = _writeGates.GetOrAdd(identifier, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            return await write();
        }
        finally
        {
            gate.Release();
        }
    }

    public Task<bool> EnsureAnimalDatabaseAsync(string identifier, CancellationToken ct = default) =>
        WriteAsync(identifier, () => EnsureAnimalDatabaseCoreAsync(identifier, ct), ct);

    // Assumes the animal's write gate is held.
    private async Task<bool> EnsureAnimalDatabaseCoreAsync(string identifier, CancellationToken ct)
    {
        if (!SqliteStorage.IsValidIdentifier(identifier))
        {
            LogRejectedIdentifier(identifier);
            return false;
        }

        if (_initialized.ContainsKey(identifier))
            return true;

        // "Never seen before" = the file did not exist prior to this call. On a restart the file is already
        // there (just not in the in-process memo), so this stays false and the device row is not re-created.
        var isNewAnimal = !File.Exists(storage.GetAnimalDatabasePath(identifier));

        await using var db = factory.Create(identifier);
        await db.Database.MigrateAsync(ct);
        _initialized[identifier] = true;

        // First-ever creation of this animal's database also registers it in the device-level Animal table.
        if (isNewAnimal)
            await deviceStore.RegisterAnimalAsync(identifier, ct);

        LogAnimalDatabaseReady(identifier);
        return true;
    }

    public Task<WriteResult> AddAnimalHistoryAsync(ApiAnimalStatus status, EventIdentity evt,
        CancellationToken ct = default) => WriteAsync(status.Identifier, async () =>
    {
        if (!await EnsureAnimalDatabaseCoreAsync(status.Identifier, ct))
            return WriteResult.Ok;

        await using var db = factory.Create(status.Identifier);
        var conflicts = new List<string>();

        var existing = await db.AnimalHistory.IgnoreQueryFilters()
            .FirstOrDefaultAsync(h => h.OccurredAt == evt.OccurredAt && h.EventIndex == evt.EventIndex, ct);

        if (existing is not null)
        {
            Conflicts.Compare(conflicts, "AnimalHistory", evt, nameof(existing.Name), existing.Name, status.Name ?? "");
            Conflicts.Compare(conflicts, "AnimalHistory", evt, nameof(existing.DcsSendX), existing.DcsSendX, status.DcsSendX);
            Conflicts.Compare(conflicts, "AnimalHistory", evt, nameof(existing.DcsSendY), existing.DcsSendY, status.DcsSendY);
            Conflicts.Compare(conflicts, "AnimalHistory", evt, nameof(existing.DcsSendZ), existing.DcsSendZ, status.DcsSendZ);
            Conflicts.Compare(conflicts, "AnimalHistory", evt, nameof(existing.TargetYLimit),
                existing.TargetYLimit, status.TargetYLimit);
        }
        else
        {
            db.AnimalHistory.Add(new Entities.AnimalHistory
            {
                Identifier = status.Identifier,
                Name = status.Name ?? "",
                DcsSendX = status.DcsSendX,
                DcsSendY = status.DcsSendY,
                DcsSendZ = status.DcsSendZ,
                TargetYLimit = status.TargetYLimit,
                OccurredAt = evt.OccurredAt,
                EventIndex = evt.EventIndex
            });

            await db.SaveChangesAsync(ct);
        }

        // The registry name is derived: the name on the latest history row in event order. For an identity
        // already recorded this is a no-op, unless an earlier run stopped between the two writes; then it repairs
        // the registry.
        var latest = await db.AnimalHistory.AsNoTracking()
            .OrderByDescending(h => h.OccurredAt).ThenByDescending(h => h.EventIndex).ThenByDescending(h => h.Id)
            .FirstOrDefaultAsync(ct);

        if (latest is not null)
            await deviceStore.SetAnimalNameAsync(status.Identifier, latest.Name,
                new EventIdentity(latest.OccurredAt, latest.EventIndex), ct);

        return WriteResult.From(conflicts);
    }, ct);

    // --- Session ------------------------------------------------------------------------------------
    //
    // Session, batch and trial columns are later-wins field families (see Compare): a replayed day must not undo a
    // later value, and in live arrival order the rules reduce to plain overwrites.

    public Task<WriteResult> ApplySessionStartedAsync(string identifier, string sessionId, DateTime when,
        bool isAnalysisDeferred, CancellationToken ct = default) => WriteAsync(identifier, async () =>
    {
        if (!await EnsureAnimalDatabaseCoreAsync(identifier, ct))
            return WriteResult.Ok;

        await using var db = factory.Create(identifier);
        var conflicts = new List<string>();

        var session = await EnsureSessionAsync(db, sessionId, when, ct);

        switch (Compare(session.StartedAt, when))
        {
            case Order.Newer:
                session.StartedAt = when;
                session.IsAnalysisDeferred = isAnalysisDeferred;
                break;

            case Order.Same:
                Conflicts.Compare(conflicts, "Session", sessionId, nameof(session.IsAnalysisDeferred),
                    session.IsAnalysisDeferred, isAnalysisDeferred);
                break;
        }

        if (conflicts.Count == 0)
            await db.SaveChangesAsync(ct);

        return WriteResult.From(conflicts);
    }, ct);

    public Task<(SessionSummaryDto? Summary, string? Conflict)> ApplySessionEndedAsync(string identifier,
        string sessionId, DateTime when, int captureTrialCount, int analysisTrialCount, int failedTrialCount,
        CancellationToken ct = default) => WriteAsync<(SessionSummaryDto?, string?)>(identifier, async () =>
    {
        if (!await EnsureAnimalDatabaseCoreAsync(identifier, ct))
            return (null, null);

        await using var db = factory.Create(identifier);
        var conflicts = new List<string>();

        var session = await EnsureSessionAsync(db, sessionId, when, ct);

        switch (Compare(session.EndedAt, when))
        {
            case Order.Newer:
                session.EndedAt = when;
                session.CaptureTrialCount = captureTrialCount;
                session.AnalysisTrialCount = analysisTrialCount;
                session.FailedTrialCount = failedTrialCount;
                break;

            case Order.Same:
                Conflicts.Compare(conflicts, "Session", sessionId, nameof(session.CaptureTrialCount),
                    session.CaptureTrialCount, captureTrialCount);
                Conflicts.Compare(conflicts, "Session", sessionId, nameof(session.AnalysisTrialCount),
                    session.AnalysisTrialCount, analysisTrialCount);
                Conflicts.Compare(conflicts, "Session", sessionId, nameof(session.FailedTrialCount),
                    session.FailedTrialCount, failedTrialCount);
                break;
        }

        if (conflicts.Count == 0)
            await db.SaveChangesAsync(ct);

        // The trial counts are queries over stored rows, so the summary is read back rather than built from the
        // tracked session.
        var summary = await ProjectSessions(db, db.Sessions.AsNoTracking().Where(s => s.Identifier == sessionId))
            .FirstOrDefaultAsync(ct);

        return (summary, WriteResult.From(conflicts).Conflict);
    }, ct);

    // --- Batch analysis -----------------------------------------------------------------------------

    public Task<WriteResult> ApplyBatchAnalysisStartedAsync(string identifier, string sessionId, string batchId,
        DateTime when, int analysisTrialCount, CancellationToken ct = default) => WriteAsync(identifier, async () =>
    {
        if (!await EnsureAnimalDatabaseCoreAsync(identifier, ct))
            return WriteResult.Ok;

        await using var db = factory.Create(identifier);
        var conflicts = new List<string>();

        var session = await EnsureSessionAsync(db, sessionId, when, ct);
        var batch = await EnsureBatchAsync(db, session, batchId, ct);

        // The batchAnalysisEnded count is authoritative and always later, so Started writes the count only while
        // no Ended has been recorded.
        switch (Compare(batch.StartedAt, when))
        {
            case Order.Newer:
                batch.StartedAt = when;
                if (batch.EndedAt is null)
                    batch.AnalysisTrialCount = analysisTrialCount;
                break;

            case Order.Same when batch.EndedAt is null:
                Conflicts.Compare(conflicts, "BatchAnalysis", batchId, nameof(batch.AnalysisTrialCount),
                    batch.AnalysisTrialCount, analysisTrialCount);
                break;
        }

        if (conflicts.Count == 0)
            await db.SaveChangesAsync(ct);

        return WriteResult.From(conflicts);
    }, ct);

    public Task<WriteResult> ApplyBatchAnalysisEndedAsync(string identifier, string sessionId, string batchId,
        DateTime when, int analysisTrialCount, int failedTrialCount, CancellationToken ct = default) =>
        WriteAsync(identifier, async () =>
    {
        if (!await EnsureAnimalDatabaseCoreAsync(identifier, ct))
            return WriteResult.Ok;

        await using var db = factory.Create(identifier);
        var conflicts = new List<string>();

        var session = await EnsureSessionAsync(db, sessionId, when, ct);
        var batch = await EnsureBatchAsync(db, session, batchId, ct);

        switch (Compare(batch.EndedAt, when))
        {
            case Order.Newer:
                batch.EndedAt = when;
                batch.AnalysisTrialCount = analysisTrialCount;   // Ended repeats it and is authoritative
                batch.FailedTrialCount = failedTrialCount;
                break;

            case Order.Same:
                Conflicts.Compare(conflicts, "BatchAnalysis", batchId, nameof(batch.AnalysisTrialCount),
                    batch.AnalysisTrialCount, analysisTrialCount);
                Conflicts.Compare(conflicts, "BatchAnalysis", batchId, nameof(batch.FailedTrialCount),
                    batch.FailedTrialCount, failedTrialCount);
                break;
        }

        if (conflicts.Count == 0)
            await db.SaveChangesAsync(ct);

        return WriteResult.From(conflicts);
    }, ct);

    // --- Trial --------------------------------------------------------------------------------------

    public Task<WriteResult> ApplyTrialEventAsync(string identifier, ApiEventKind kind, TrialEventValues values,
        CancellationToken ct = default) => WriteAsync(identifier, async () =>
    {
        if (!await EnsureAnimalDatabaseCoreAsync(identifier, ct))
            return WriteResult.Ok;

        await using var db = factory.Create(identifier);
        var conflicts = new List<string>();
        var when = values.When;
        var key = $"({values.SessionId}, {values.TrialId})";

        var trial = await EnsureTrialForEventAsync(db, values.SessionId, values.TrialId, values.BatchId, when,
            conflicts, ct);

        // A time-only family: newer writes, older and equal (the same event) write nothing.
        void Time(DateTime? stored, Action<DateTime> set)
        {
            if (Compare(stored, when) == Order.Newer)
                set(when);
        }

        // A family of a time and a value: newer writes both, an equal time with a different value is a conflict.
        void Family<T>(DateTime? stored, T storedValue, T value, string field, Action set)
        {
            switch (Compare(stored, when))
            {
                case Order.Newer:
                    set();
                    break;
                case Order.Same:
                    Conflicts.Compare(conflicts, "Trial", key, field, storedValue, value);
                    break;
            }
        }

        // Enabled is final once seen, so TrialStarted may record it; only the end of the capture can say autoclamp
        // was off throughout. The value is derived from context, so on an equal time a difference is a correction,
        // not a conflict, and unknown never replaces a known state. Call before the event's own time is stored.
        void AutoClampState(DateTime? stored)
        {
            if (values.AutoClampEnabled is { } enabled && Compare(stored, when) != Order.Older
                && (enabled || kind == ApiEventKind.TrialCaptureEnded))
                trial.AutoClampEnabled = enabled;
        }

        // First-seen wins: these may fire more than once, and the earliest sighting is the one that counts --
        // even when a load supplies it after a later one.
        static bool Earlier(DateTime? stored, DateTime when) => stored is null || when < stored;

        switch (kind)
        {
            case ApiEventKind.TrialStarted:
                AutoClampState(trial.StartedAt);
                Family(trial.StartedAt, trial.Reason, values.Reason, nameof(trial.Reason),
                    () => { trial.StartedAt = when; trial.Reason = values.Reason; });
                break;

            case ApiEventKind.TrialPelletPresented:
                Time(trial.PelletPresentedAt, w => trial.PelletPresentedAt = w);
                break;

            case ApiEventKind.TrialCaptureEnded:
                AutoClampState(trial.CaptureEndedAt);
                Time(trial.CaptureEndedAt, w => trial.CaptureEndedAt = w);
                break;

            case ApiEventKind.TrialEnded:
                Family(trial.EndedAt, trial.Result, values.Result, nameof(trial.Result),
                    () => { trial.EndedAt = when; trial.Result = values.Result; });
                break;

            case ApiEventKind.TrialPelletSeen:
                if (Earlier(trial.PelletSeenAt, when)) trial.PelletSeenAt = when;
                break;

            case ApiEventKind.TrialAnimalSeen:
                if (Earlier(trial.AnimalSeenAt, when)) trial.AnimalSeenAt = when;
                break;

            case ApiEventKind.TrialRightHandSeen:
                if (Earlier(trial.RightHandSeenAt, when)) trial.RightHandSeenAt = when;
                break;

            // Record only what we see: an *Error sets ONLY its own column. The API docs say an error implies
            // its non-error counterpart, but that inference belongs to consumers, not to this capture layer.
            // The error columns store no time of their own, so each has a provenance column to compare against.
            case ApiEventKind.IntertrialSegmentationBegin:
                Time(trial.IntertrialSegmentationBeginAt, w => trial.IntertrialSegmentationBeginAt = w);
                break;

            case ApiEventKind.IntertrialSegmentationEnd:
                Time(trial.IntertrialSegmentationEndAt, w => trial.IntertrialSegmentationEndAt = w);
                break;

            case ApiEventKind.IntertrialSegmentationError:
                Family(trial.IntertrialSegmentationErrorAt, trial.IntertrialSegmentationError, values.Error,
                    nameof(trial.IntertrialSegmentationError), () =>
                    {
                        trial.IntertrialSegmentationError = values.Error;
                        trial.IntertrialSegmentationErrorAt = when;
                    });
                break;

            case ApiEventKind.IntertrialSegmentationSave:
                Family(trial.IntertrialSegmentationSaveAt, trial.IntertrialSegmentationSaveLocation, values.Location,
                    nameof(trial.IntertrialSegmentationSaveLocation), () =>
                    {
                        trial.IntertrialSegmentationSaveAt = when;
                        trial.IntertrialSegmentationSaveLocation = values.Location;
                    });
                break;

            case ApiEventKind.IntertrialSegmentationSaveError:
                Family(trial.IntertrialSegmentationSaveErrorAt, trial.IntertrialSegmentationSaveError, values.Error,
                    nameof(trial.IntertrialSegmentationSaveError), () =>
                    {
                        trial.IntertrialSegmentationSaveError = values.Error;
                        trial.IntertrialSegmentationSaveErrorAt = when;
                    });
                break;

            case ApiEventKind.IntertrialDetectionBegin:
                Time(trial.IntertrialDetectionBeginAt, w => trial.IntertrialDetectionBeginAt = w);
                break;

            case ApiEventKind.IntertrialDetectionEnd:
                Time(trial.IntertrialDetectionEndAt, w => trial.IntertrialDetectionEndAt = w);
                break;

            case ApiEventKind.IntertrialDetectionError:
                Family(trial.IntertrialDetectionErrorAt, trial.IntertrialDetectionError, values.Error,
                    nameof(trial.IntertrialDetectionError), () =>
                    {
                        trial.IntertrialDetectionError = values.Error;
                        trial.IntertrialDetectionErrorAt = when;
                    });
                break;

            case ApiEventKind.IntertrialDetectionSave:
                Family(trial.IntertrialDetectionSaveAt, trial.IntertrialDetectionSaveLocation, values.Location,
                    nameof(trial.IntertrialDetectionSaveLocation), () =>
                    {
                        trial.IntertrialDetectionSaveAt = when;
                        trial.IntertrialDetectionSaveLocation = values.Location;
                    });
                break;

            case ApiEventKind.IntertrialDetectionSaveError:
                Family(trial.IntertrialDetectionSaveErrorAt, trial.IntertrialDetectionSaveError, values.Error,
                    nameof(trial.IntertrialDetectionSaveError), () =>
                    {
                        trial.IntertrialDetectionSaveError = values.Error;
                        trial.IntertrialDetectionSaveErrorAt = when;
                    });
                break;

            // Later wins. The docs allow multiple per trial, but in practice this is very nearly impossible, so a
            // single column is enough -- and comparing times alone is exact.
            case ApiEventKind.IntertrialPelletShift:
                Family(trial.IntertrialPelletShiftAt, trial.IntertrialPelletShift, values.PelletShiftJson,
                    nameof(trial.IntertrialPelletShift), () =>
                    {
                        trial.IntertrialPelletShift = values.PelletShiftJson;
                        trial.IntertrialPelletShiftAt = when;
                    });
                break;

            default:
                LogUnhandledTrialEvent(kind);
                break;
        }

        if (conflicts.Count == 0)
            await db.SaveChangesAsync(ct);

        return WriteResult.From(conflicts);
    }, ct);

    public Task<WriteResult> ApplyAutoClampEventAsync(string identifier, ApiEventKind kind,
        AutoClampEventValues values, CancellationToken ct = default)
    {
        if (kind is not (ApiEventKind.AutoClampEngaged or ApiEventKind.AutoClampPlayReleaseTone
            or ApiEventKind.AutoClampPreDisengage or ApiEventKind.AutoClampDisengaged))
        {
            LogUnhandledAutoClampEvent(kind);
            return Task.FromResult(WriteResult.Ok);
        }

        return WriteAsync(identifier, async () =>
        {
            if (!await EnsureAnimalDatabaseCoreAsync(identifier, ct))
                return WriteResult.Ok;

            await using var db = factory.Create(identifier);
            var conflicts = new List<string>();
            var when = values.When;

            var session = string.IsNullOrWhiteSpace(values.SessionId)
                ? null
                : await EnsureSessionAsync(db, values.SessionId, when, ct);

            // Engaged opens the attempt it identifies; a closing event goes to the attempt its context says is
            // open (the key), or, with no key, to the attempt open at its position. Failing that, it may be the
            // first event of a partial attempt already recorded under another session (live had the session
            // wrong), which it identifies.
            var attempt = kind == ApiEventKind.AutoClampEngaged ? await FindAttemptAsync(db, values.Event, ct)
                : values.Attempt is { } key ? await FindAttemptAsync(db, key, ct)
                : await FindOpenAutoClampAttemptAsync(db, session, values.Event, ct)
                    ?? await FindAttemptAsync(db, values.Event, ct);

            if (attempt is { DeletedAt: not null })
            {
                LogAutoClampAttemptDeleted(kind, attempt.Id);
                return WriteResult.Ok;
            }

            if (attempt is null)
            {
                if (kind != ApiEventKind.AutoClampEngaged)
                    LogAutoClampEventWithoutOpenAttempt(kind, values.SessionId);

                var id = kind == ApiEventKind.AutoClampEngaged ? values.Event : values.Attempt ?? values.Event;
                attempt = new Entities.AutoClampAttempt
                {
                    Session = session, OccurredAt = id.OccurredAt, EventIndex = id.EventIndex
                };
                db.AutoClampAttempts.Add(attempt);
            }
            else if (values.SessionKnown && !SameSession(attempt, session))
            {
                // The session is derived from context. A known context -- "no session" included -- corrects it;
                // an unknown one leaves it.
                attempt.Session = session;
                if (session is null)
                    attempt.SessionId = null;
            }

            // Live missed this attempt's Engaged and built a partial attempt from its closing events, identified
            // by the first of them. Fold it into the keyed attempt and soft-delete it: the one row a load removes.
            if (kind != ApiEventKind.AutoClampEngaged && values.Attempt is not null)
            {
                var partial = await FindAttemptAsync(db, values.Event, ct);
                if (partial is not null && !ReferenceEquals(partial, attempt) && partial.EngagedAt is null
                    && partial.DeletedAt is null)
                {
                    MergePartial(attempt, partial, conflicts);
                    db.Remove(partial);
                }
            }

            ApplyAutoClampColumns(kind, attempt, values, conflicts);

            await db.SaveChangesAsync(ct);
            return WriteResult.From(conflicts);
        }, ct);
    }

    private static bool SameSession(Entities.AutoClampAttempt attempt, Entities.Session? session) =>
        session is null ? attempt.SessionId is null : !IsUnsaved(session) && attempt.SessionId == session.Id;

    private static string AttemptKey(Entities.AutoClampAttempt a) => $"({a.OccurredAt:O}, {a.EventIndex})";

    // Tone and pre-disengage are earliest-wins; Disengaged overwrites. An equal time with a different value is a
    // conflict that keeps the stored value.
    private static void ApplyAutoClampColumns(ApiEventKind kind, Entities.AutoClampAttempt attempt,
        AutoClampEventValues values, List<string> conflicts)
    {
        var when = values.When;
        var key = AttemptKey(attempt);

        switch (kind)
        {
            case ApiEventKind.AutoClampEngaged:
                if (attempt.EngagedAt is null)
                {
                    attempt.EngagedAt = when;
                    attempt.EngagedIntensity = values.Intensity;
                }
                else if (attempt.EngagedAt == when)
                {
                    Conflicts.Compare(conflicts, "AutoClampAttempt", key, nameof(attempt.EngagedIntensity),
                        attempt.EngagedIntensity, values.Intensity);
                }
                break;

            case ApiEventKind.AutoClampPlayReleaseTone:
                if (attempt.ReleaseTonePlayedAt is null || when < attempt.ReleaseTonePlayedAt)
                {
                    attempt.ReleaseTonePlayedAt = when;
                    attempt.ReleaseToneFrequency = values.Frequency;
                    attempt.ReleaseToneDuration = values.Duration;
                }
                else if (attempt.ReleaseTonePlayedAt == when)
                {
                    Conflicts.Compare(conflicts, "AutoClampAttempt", key, nameof(attempt.ReleaseToneFrequency),
                        attempt.ReleaseToneFrequency, values.Frequency);
                    Conflicts.Compare(conflicts, "AutoClampAttempt", key, nameof(attempt.ReleaseToneDuration),
                        attempt.ReleaseToneDuration, values.Duration);
                }
                break;

            case ApiEventKind.AutoClampPreDisengage:
                if (attempt.PreDisengagedAt is null || when < attempt.PreDisengagedAt)
                {
                    attempt.PreDisengagedAt = when;
                    attempt.PreDisengageIntensity = values.Intensity;
                }
                else if (attempt.PreDisengagedAt == when)
                {
                    Conflicts.Compare(conflicts, "AutoClampAttempt", key, nameof(attempt.PreDisengageIntensity),
                        attempt.PreDisengageIntensity, values.Intensity);
                }
                break;

            case ApiEventKind.AutoClampDisengaged:
                if (attempt.DisengagedAt == when)
                {
                    Conflicts.Compare(conflicts, "AutoClampAttempt", key, nameof(attempt.DisengagedIntensity),
                        attempt.DisengagedIntensity, values.Intensity);
                }
                else
                {
                    attempt.DisengagedAt = when;
                    attempt.DisengagedIntensity = values.Intensity;
                }
                break;
        }
    }

    // The partial's columns fill whatever the keyed attempt lacks; a column both hold with different values is a
    // conflict that keeps the keyed value.
    private static void MergePartial(Entities.AutoClampAttempt keyed, Entities.AutoClampAttempt partial,
        List<string> conflicts)
    {
        var key = AttemptKey(keyed);

        if (partial.ReleaseTonePlayedAt is not null)
        {
            if (keyed.ReleaseTonePlayedAt is null)
            {
                keyed.ReleaseTonePlayedAt = partial.ReleaseTonePlayedAt;
                keyed.ReleaseToneFrequency = partial.ReleaseToneFrequency;
                keyed.ReleaseToneDuration = partial.ReleaseToneDuration;
            }
            else
            {
                Conflicts.Compare(conflicts, "AutoClampAttempt", key, nameof(keyed.ReleaseTonePlayedAt),
                    keyed.ReleaseTonePlayedAt, partial.ReleaseTonePlayedAt);
                Conflicts.Compare(conflicts, "AutoClampAttempt", key, nameof(keyed.ReleaseToneFrequency),
                    keyed.ReleaseToneFrequency, partial.ReleaseToneFrequency);
                Conflicts.Compare(conflicts, "AutoClampAttempt", key, nameof(keyed.ReleaseToneDuration),
                    keyed.ReleaseToneDuration, partial.ReleaseToneDuration);
            }
        }

        if (partial.PreDisengagedAt is not null)
        {
            if (keyed.PreDisengagedAt is null)
            {
                keyed.PreDisengagedAt = partial.PreDisengagedAt;
                keyed.PreDisengageIntensity = partial.PreDisengageIntensity;
            }
            else
            {
                Conflicts.Compare(conflicts, "AutoClampAttempt", key, nameof(keyed.PreDisengagedAt),
                    keyed.PreDisengagedAt, partial.PreDisengagedAt);
                Conflicts.Compare(conflicts, "AutoClampAttempt", key, nameof(keyed.PreDisengageIntensity),
                    keyed.PreDisengageIntensity, partial.PreDisengageIntensity);
            }
        }

        if (partial.DisengagedAt is not null)
        {
            if (keyed.DisengagedAt is null)
            {
                keyed.DisengagedAt = partial.DisengagedAt;
                keyed.DisengagedIntensity = partial.DisengagedIntensity;
            }
            else
            {
                Conflicts.Compare(conflicts, "AutoClampAttempt", key, nameof(keyed.DisengagedAt),
                    keyed.DisengagedAt, partial.DisengagedAt);
                Conflicts.Compare(conflicts, "AutoClampAttempt", key, nameof(keyed.DisengagedIntensity),
                    keyed.DisengagedIntensity, partial.DisengagedIntensity);
            }
        }
    }

    // --- Intertrial result --------------------------------------------------------------------------

    public Task<WriteResult> ReplaceIntertrialResultAsync(string identifier, string sessionId, int trialId,
        string? batchId, IntertrialResponse responseData, EventIdentity evt, CancellationToken ct = default) =>
        WriteAsync(identifier, async () =>
    {
        if (!await EnsureAnimalDatabaseCoreAsync(identifier, ct))
            return WriteResult.Ok;

        await using var db = factory.Create(identifier);
        var conflicts = new List<string>();

        var trial = await EnsureTrialForEventAsync(db, sessionId, trialId, batchId, evt.OccurredAt, conflicts, ct);

        // A trial we just created has no result to replace (and no Id to query by yet).
        var existing = trial.Id == 0
            ? null
            : await db.IntertrialResults.IgnoreQueryFilters()
                .Where(r => r.TrialId == trial.Id)
                .Select(r => new { r.Id, r.OccurredAt, r.EventIndex })
                .FirstOrDefaultAsync(ct);

        if (existing is not null && existing.OccurredAt == evt.OccurredAt && existing.EventIndex == evt.EventIndex)
        {
            var difference = await DescribeIntertrialDifferenceAsync(db, existing.Id, responseData, ct);
            if (difference is not null)
                conflicts.Add(Conflicts.Describe("IntertrialResult", $"({sessionId}, {trialId})", difference.Value.Field,
                    difference.Value.Stored, difference.Value.Incoming));
            else if (conflicts.Count == 0)
                await db.SaveChangesAsync(ct);   // the session's FirstEventAt may still have moved

            return WriteResult.From(conflicts);
        }

        // A result from a later response stays: an older response never replaces a newer one.
        if (existing is not null && (existing.OccurredAt > evt.OccurredAt
            || (existing.OccurredAt == evt.OccurredAt && existing.EventIndex > evt.EventIndex)))
        {
            if (conflicts.Count == 0)
                await db.SaveChangesAsync(ct);
            return WriteResult.From(conflicts);
        }

        if (conflicts.Count > 0)
            return WriteResult.From(conflicts);

        // Null on the first write, so the common path keeps the implicit SaveChanges transaction it has today.
        // On a replacement the deletes and the insert below must commit together: ExecuteDeleteAsync commits
        // immediately, so without this an insert failure would leave the trial with NO result after its durable
        // one had already been destroyed. ExecuteDeleteAsync joins the ambient transaction automatically.
        await using var tx = existing is null ? null : await db.Database.BeginTransactionAsync(ct);

        if (existing is not null)
        {
            var id = existing.Id;

            // Hard delete, not Remove(): ApplyAudit turns a Remove of an ISoftDelete entity into a DeletedAt
            // stamp, and the unique index on TrialId counts those tombstones -- a soft-deleted result would
            // block the insert below. IgnoreQueryFilters above is load-bearing for the same reason: the row
            // being replaced may already be soft-deleted and therefore invisible to a filtered query.
            //
            // The children go explicitly rather than by the FK's cascade: it keeps the intent on the page and
            // does not depend on SQLite having foreign keys enforced.
            await db.RawReachEvents.IgnoreQueryFilters()
                .Where(r => r.IntertrialResultId == id).ExecuteDeleteAsync(ct);
            await db.HandReachEvents.IgnoreQueryFilters()
                .Where(r => r.IntertrialResultId == id).ExecuteDeleteAsync(ct);
            await db.OtherReachEvents.IgnoreQueryFilters()
                .Where(r => r.IntertrialResultId == id).ExecuteDeleteAsync(ct);
            await db.IntertrialResults.IgnoreQueryFilters()
                .Where(r => r.Id == id).ExecuteDeleteAsync(ct);
        }

        var result = new Entities.IntertrialResult
        {
            Trial = trial,   // navigation, so this works for a trial that is not saved yet
            OccurredAt = evt.OccurredAt,
            EventIndex = evt.EventIndex,
            RhMaxVpList = responseData.RhMaxVpList,
            FoodConsumed = responseData.FoodConsumed,
            SuccessfulReaches = responseData.SuccessfulReaches,
            TotalReaches = responseData.TotalReaches
        };

        db.IntertrialResults.Add(result);

        foreach (var reachEvent in responseData.ReachEvents)
        {
            var row = ToReachRow<Entities.RawReachEvent>(reachEvent, result);
            row.Trial = trial;   // the one child that also links straight to the trial
            db.RawReachEvents.Add(row);
        }

        foreach (var handEvent in responseData.HandEvents)
            db.HandReachEvents.Add(ToReachRow<Entities.HandReachEvent>(handEvent, result));

        foreach (var otherEvent in responseData.OtherEvents)
            db.OtherReachEvents.Add(ToReachRow<Entities.OtherReachEvent>(otherEvent, result));

        await db.SaveChangesAsync(ct);

        if (tx is not null)
            await tx.CommitAsync(ct);

        return WriteResult.Ok;
    }, ct);

    // The first difference between a stored result and a response for the same event, or null when they agree.
    // Exact equality is right: both paths carry Python's round-trip float text, and SQLite and the JSON converter
    // store doubles exactly.
    private static async Task<(string Field, string? Stored, string? Incoming)?> DescribeIntertrialDifferenceAsync(
        AnimalDbContext db, int resultId, IntertrialResponse response, CancellationToken ct)
    {
        var stored = await db.IntertrialResults.IgnoreQueryFilters().AsNoTracking()
            .FirstAsync(r => r.Id == resultId, ct);

        if (stored.FoodConsumed != response.FoodConsumed)
            return (nameof(stored.FoodConsumed), Text(stored.FoodConsumed), Text(response.FoodConsumed));
        if (stored.SuccessfulReaches != response.SuccessfulReaches)
            return (nameof(stored.SuccessfulReaches), Text(stored.SuccessfulReaches), Text(response.SuccessfulReaches));
        if (stored.TotalReaches != response.TotalReaches)
            return (nameof(stored.TotalReaches), Text(stored.TotalReaches), Text(response.TotalReaches));
        if (!SameVantagePoints(stored.RhMaxVpList, response.RhMaxVpList))
            return (nameof(stored.RhMaxVpList), JsonSerializer.Serialize(stored.RhMaxVpList),
                JsonSerializer.Serialize(response.RhMaxVpList));

        var raw = await db.RawReachEvents.IgnoreQueryFilters().AsNoTracking()
            .Where(r => r.IntertrialResultId == resultId).OrderBy(r => r.Id).ToListAsync(ct);
        var hand = await db.HandReachEvents.IgnoreQueryFilters().AsNoTracking()
            .Where(r => r.IntertrialResultId == resultId).OrderBy(r => r.Id).ToListAsync(ct);
        var other = await db.OtherReachEvents.IgnoreQueryFilters().AsNoTracking()
            .Where(r => r.IntertrialResultId == resultId).OrderBy(r => r.Id).ToListAsync(ct);

        return DescribeReachDifference("RawReachEvents", raw, response.ReachEvents)
            ?? DescribeReachDifference("HandReachEvents", hand, response.HandEvents)
            ?? DescribeReachDifference("OtherReachEvents", other, response.OtherEvents);

        static string Text(int value) => value.ToString(CultureInfo.InvariantCulture);
    }

    private static bool SameVantagePoints(IReadOnlyList<IReadOnlyList<double>?>? a,
        IReadOnlyList<IReadOnlyList<double>?>? b)
    {
        if (a is null || b is null)
            return a is null && b is null;
        if (a.Count != b.Count)
            return false;

        for (var i = 0; i < a.Count; i++)
        {
            if (a[i] is null || b[i] is null)
            {
                if (a[i] is not null || b[i] is not null)
                    return false;
                continue;
            }

            if (!a[i]!.SequenceEqual(b[i]!))
                return false;
        }

        return true;
    }

    private static (string Field, string? Stored, string? Incoming)? DescribeReachDifference<TReach>(string list,
        IReadOnlyList<TReach> stored, IReadOnlyList<ReachEvent> incoming) where TReach : Entities.ReachEventBase
    {
        if (stored.Count != incoming.Count)
            return ($"{list}.Count", stored.Count.ToString(CultureInfo.InvariantCulture),
                incoming.Count.ToString(CultureInfo.InvariantCulture));

        for (var i = 0; i < stored.Count; i++)
        {
            var s = stored[i];
            var e = incoming[i];
            var field =
                s.Method != ReachEventMethod.ToCode(e.Method) ? nameof(s.Method)
                : s.Outcome != ReachEventOutcome.ToCode(e.Outcome) ? nameof(s.Outcome)
                : s.FirstFrame != e.Init ? nameof(s.FirstFrame)
                : s.LastFrame != e.End ? nameof(s.LastFrame)
                : s.MaxFrame != e.Max ? nameof(s.MaxFrame)
                : s.DelaySincePresented != e.DelaySincePresented ? nameof(s.DelaySincePresented)
                : null;

            if (field is not null)
                return ($"{list}[{i}].{field}", JsonSerializer.Serialize(s, JsonDefaults.CamelCase),
                    JsonSerializer.Serialize(e, JsonDefaults.CamelCase));
        }

        return null;
    }

    // Parents are wired by NAVIGATION, never by id, so EF orders the inserts and the whole graph still lands in
    // one SaveChanges even though the result has no key yet.
    private static TReach ToReachRow<TReach>(ReachEvent source, Entities.IntertrialResult result)
        where TReach : Entities.ReachEventBase, new() => new()
        {
            IntertrialResult = result,
            OccurredAt = result.OccurredAt,
            Method = ReachEventMethod.ToCode(source.Method),
            Outcome = ReachEventOutcome.ToCode(source.Outcome),
            FirstFrame = source.Init,
            LastFrame = source.End,
            MaxFrame = source.Max,
            DelaySincePresented = source.DelaySincePresented
        };

    // A read must never create the database. True only when the identifier is valid AND the animal's database
    // already exists (in-process memo or on disk) — otherwise the animal simply has no data yet.
    private bool CanRead(string identifier)
    {
        if (!SqliteStorage.IsValidIdentifier(identifier))
        {
            LogRejectedIdentifier(identifier);
            return false;
        }

        return _initialized.ContainsKey(identifier) || File.Exists(storage.GetAnimalDatabasePath(identifier));
    }

    // Trial projection shared by the trials list and the single-trial/session-detail reads. One variant: the
    // counts are the whole of it, and RightHandReaches is left null for WithRightHandReachesAsync to fill on
    // the expand paths.
    //
    // The result-owned counts are scalar subqueries, which SQLite handles. The rows behind them are NOT
    // projected here: that is a correlated collection subquery across the optional IntertrialResult reference,
    // which EF can only express as SQL APPLY -- and SQLite has no APPLY, in either the guarded or the
    // unguarded form. Hence the separate round trip.
    private static readonly Expression<Func<JudgedTrial, TrialDto>> ProjectTrial = j => new TrialDto(
        j.Trial.Identifier, j.Trial.BatchAnalysis != null ? j.Trial.BatchAnalysis.Identifier : null,
        j.Trial.Reason, j.Trial.Result,
        j.Trial.StartedAt, j.Trial.PelletPresentedAt, j.Trial.PelletSeenAt, j.Trial.AnimalSeenAt,
        j.Trial.RightHandSeenAt, j.Trial.CaptureEndedAt, j.Trial.EndedAt,
        j.Trial.IntertrialSegmentationBeginAt, j.Trial.IntertrialSegmentationEndAt,
        j.Trial.IntertrialSegmentationError, j.Trial.IntertrialSegmentationSaveAt,
        j.Trial.IntertrialSegmentationSaveLocation, j.Trial.IntertrialSegmentationSaveError,
        j.Trial.IntertrialDetectionBeginAt, j.Trial.IntertrialDetectionEndAt,
        j.Trial.IntertrialDetectionError, j.Trial.IntertrialDetectionSaveAt,
        j.Trial.IntertrialDetectionSaveLocation, j.Trial.IntertrialDetectionSaveError,
        j.Trial.IntertrialPelletShift,
        j.Trial.IntertrialResult != null
            ? j.Trial.IntertrialResult.HandReachEvents.Count(r => r.Method == ReachEventMethod.RightHandCode)
            : 0,
        j.Trial.RawReachEvents.Count,
        j.Trial.IntertrialResult != null ? j.Trial.IntertrialResult.HandReachEvents.Count : 0,
        j.Trial.IntertrialResult != null ? j.Trial.IntertrialResult.OtherReachEvents.Count : 0,
        j.Trial.IntertrialResult != null ? (int?)j.Trial.IntertrialResult.FoodConsumed : null,
        j.Trial.IntertrialResult != null ? (int?)j.Trial.IntertrialResult.SuccessfulReaches : null,
        j.Trial.IntertrialResult != null ? (int?)j.Trial.IntertrialResult.TotalReaches : null,
        j.Trial.IntertrialResult != null ? j.Trial.IntertrialResult.RhMaxVpList : null,
        j.Trial.AutoClampEnabled, j.AutoClampEngaged, j.Evasion,
        null);

    // Session projection shared by the list, the detail and the SessionEnded summary, so all three report the same
    // counts.
    private static IQueryable<SessionSummaryDto> ProjectSessions(AnimalDbContext db,
        IQueryable<Entities.Session> sessions)
    {
        var judged = db.Trials.Judge(db);

        return sessions
            .Select(s => new
            {
                Session = s,
                IsJudged = judged.Any(j => j.Trial.SessionId == s.Id && j.Evasion != null),
                Confirmed = judged.Count(j => j.Trial.SessionId == s.Id && j.Evasion == AutoClampEvasion.Confirmed),
                Undetermined = judged.Count(j => j.Trial.SessionId == s.Id
                    && j.Evasion == AutoClampEvasion.Undetermined)
            })
            .Select(x => new SessionSummaryDto(x.Session.Identifier, x.Session.StartedAt, x.Session.EndedAt,
                x.Session.IsAnalysisDeferred, x.Session.CaptureTrialCount, x.Session.AnalysisTrialCount,
                x.Session.FailedTrialCount, x.IsJudged ? (int?)x.Confirmed : null,
                x.IsJudged ? (int?)x.Undetermined : null, x.Session.AutoClampAttempts.Count));
    }

    // Fills RightHandReaches on an already-materialised set of trials, keyed by the trial's Identifier --
    // unique within a session, and every caller is session-scoped. A trial with no result (or no matching
    // rows) gets an empty list, never null: null is reserved for "not expanded".
    private static async Task<List<TrialDto>> WithRightHandReachesAsync(AnimalDbContext db, int sessionId,
        List<TrialDto> trials, CancellationToken ct)
    {
        if (trials.Count == 0)
            return trials;

        var identifiers = trials.Select(t => t.Identifier).ToList();

        var rows = await db.HandReachEvents.AsNoTracking()
            .Where(r => r.Method == ReachEventMethod.RightHandCode
                && r.IntertrialResult!.Trial!.SessionId == sessionId
                && identifiers.Contains(r.IntertrialResult.Trial.Identifier))
            .OrderBy(r => r.Id)
            .Select(r => new
            {
                Identifier = r.IntertrialResult!.Trial!.Identifier,
                // Hand events have no TrialId column of their own; it comes through the result.
                Dto = new ReachEventDto(r.Id, r.OccurredAt, r.IntertrialResult.TrialId, r.Method, r.Outcome,
                    r.FirstFrame, r.LastFrame, r.MaxFrame, r.DelaySincePresented)
            })
            .ToListAsync(ct);

        var byTrial = rows.GroupBy(x => x.Identifier)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<ReachEventDto>)[.. g.Select(x => x.Dto)]);

        return [.. trials.Select(t => t with
        {
            RightHandReaches = byTrial.GetValueOrDefault(t.Identifier, [])
        })];
    }

    public async Task<PagedResult<ReachEventDto>> GetRawReachEventsAsync(string identifier, DateTime since,
        int[] methods, int[] outcomes, PageRequest page, CancellationToken ct = default)
    {
        if (!CanRead(identifier))
            return PagedResult<ReachEventDto>.Empty(page.Page, page.PageSize);

        await using var db = factory.Create(identifier);

        var q = FilteredReaches(db.RawReachEvents.AsNoTracking(), since, methods, outcomes);

        var total = await q.CountAsync(ct);

        var items = await PageReaches(q, page).Select(ProjectRawReach).ToListAsync(ct);

        return new PagedResult<ReachEventDto>(items, page.Page, page.PageSize, total);
    }

    public async Task<int> CountRawReachEventsAsync(string identifier, DateTime since, int[] methods, int[] outcomes,
        CancellationToken ct = default)
    {
        if (!CanRead(identifier))
            return 0;

        await using var db = factory.Create(identifier);
        return await FilteredReaches(db.RawReachEvents.AsNoTracking(), since, methods, outcomes).CountAsync(ct);
    }

    public async Task<PagedResult<ReachEventDto>> GetHandReachEventsAsync(string identifier, DateTime since,
        int[] methods, int[] outcomes, PageRequest page, CancellationToken ct = default)
    {
        if (!CanRead(identifier))
            return PagedResult<ReachEventDto>.Empty(page.Page, page.PageSize);

        await using var db = factory.Create(identifier);

        var q = FilteredReaches(db.HandReachEvents.AsNoTracking(), since, methods, outcomes);

        var total = await q.CountAsync(ct);

        var items = await PageReaches(q, page).Select(ProjectChildReach<Entities.HandReachEvent>()).ToListAsync(ct);

        return new PagedResult<ReachEventDto>(items, page.Page, page.PageSize, total);
    }

    public async Task<int> CountHandReachEventsAsync(string identifier, DateTime since, int[] methods,
        int[] outcomes, CancellationToken ct = default)
    {
        if (!CanRead(identifier))
            return 0;

        await using var db = factory.Create(identifier);
        return await FilteredReaches(db.HandReachEvents.AsNoTracking(), since, methods, outcomes).CountAsync(ct);
    }

    public async Task<PagedResult<ReachEventDto>> GetOtherReachEventsAsync(string identifier, DateTime since,
        int[] methods, int[] outcomes, PageRequest page, CancellationToken ct = default)
    {
        if (!CanRead(identifier))
            return PagedResult<ReachEventDto>.Empty(page.Page, page.PageSize);

        await using var db = factory.Create(identifier);

        var q = FilteredReaches(db.OtherReachEvents.AsNoTracking(), since, methods, outcomes);

        var total = await q.CountAsync(ct);

        var items = await PageReaches(q, page).Select(ProjectChildReach<Entities.OtherReachEvent>()).ToListAsync(ct);

        return new PagedResult<ReachEventDto>(items, page.Page, page.PageSize, total);
    }

    public async Task<int> CountOtherReachEventsAsync(string identifier, DateTime since, int[] methods,
        int[] outcomes, CancellationToken ct = default)
    {
        if (!CanRead(identifier))
            return 0;

        await using var db = factory.Create(identifier);
        return await FilteredReaches(db.OtherReachEvents.AsNoTracking(), since, methods, outcomes).CountAsync(ct);
    }

    // Shared filtered query behind the three Get*/Count* reach pairs (the counts skip ordering/paging). The
    // three columns it touches are the inherited ones, so a table that later grows one of its own is
    // unaffected -- and one that needs a genuinely different query simply stops calling this.
    private static IQueryable<T> FilteredReaches<T>(IQueryable<T> set, DateTime since, int[] methods,
        int[] outcomes) where T : Entities.ReachEventBase
    {
        var q = set.Where(r => r.OccurredAt >= since);
        if (methods.Length > 0) q = q.Where(r => methods.Contains(r.Method));
        if (outcomes.Length > 0) q = q.Where(r => outcomes.Contains(r.Outcome));
        return q;
    }

    private static IQueryable<T> PageReaches<T>(IQueryable<T> q, PageRequest page)
        where T : Entities.ReachEventBase =>
        q.OrderByDescending(r => r.OccurredAt).ThenByDescending(r => r.Id).Skip(page.Skip).Take(page.PageSize);

    // Two projections rather than one: ReachEventDto.TrialId comes off RawReachEvent's own column, while the
    // other two tables have no such column and reach the trial through their result -- an extra join, which is
    // why RawReachEvent does not go through the generic one.
    private static readonly Expression<Func<Entities.RawReachEvent, ReachEventDto>> ProjectRawReach = r =>
        new ReachEventDto(r.Id, r.OccurredAt, r.TrialId, r.Method, r.Outcome, r.FirstFrame, r.LastFrame,
            r.MaxFrame, r.DelaySincePresented);

    private static Expression<Func<T, ReachEventDto>> ProjectChildReach<T>() where T : Entities.ReachEventBase =>
        r => new ReachEventDto(r.Id, r.OccurredAt, r.IntertrialResult!.TrialId, r.Method, r.Outcome,
            r.FirstFrame, r.LastFrame, r.MaxFrame, r.DelaySincePresented);

    public async Task<PagedResult<IntertrialResultRecordDto>> GetIntertrialResultsAsync(string identifier,
        DateTime since, PageRequest page, CancellationToken ct = default)
    {
        if (!CanRead(identifier))
            return PagedResult<IntertrialResultRecordDto>.Empty(page.Page, page.PageSize);

        await using var db = factory.Create(identifier);

        var q = db.IntertrialResults.AsNoTracking().Where(r => r.OccurredAt >= since);

        var total = await q.CountAsync(ct);

        var items = await q.OrderByDescending(r => r.OccurredAt).ThenByDescending(r => r.EventIndex).ThenByDescending(r => r.Id)
            .Skip(page.Skip).Take(page.PageSize)
            .Select(ProjectIntertrialResult).ToListAsync(ct);

        return new PagedResult<IntertrialResultRecordDto>(items, page.Page, page.PageSize, total);
    }

    public async Task<int> CountIntertrialResultsAsync(string identifier, DateTime since,
        CancellationToken ct = default)
    {
        if (!CanRead(identifier))
            return 0;

        await using var db = factory.Create(identifier);
        return await db.IntertrialResults.AsNoTracking().Where(r => r.OccurredAt >= since).CountAsync(ct);
    }

    private static readonly Expression<Func<Entities.IntertrialResult, IntertrialResultRecordDto>>
        ProjectIntertrialResult = r => new IntertrialResultRecordDto(r.Id, r.OccurredAt,
            r.Trial!.Session!.Identifier, r.Trial.Identifier,
            r.Trial.BatchAnalysis != null ? r.Trial.BatchAnalysis.Identifier : null,
            r.FoodConsumed, r.SuccessfulReaches, r.TotalReaches, r.RhMaxVpList);

    public async Task<PagedResult<SessionSummaryDto>> GetSessionsAsync(string identifier, SessionFilter filter,
        PageRequest page, CancellationToken ct = default)
    {
        if (!CanRead(identifier))
            return PagedResult<SessionSummaryDto>.Empty(page.Page, page.PageSize);

        await using var db = factory.Create(identifier);

        var q = FilteredSessions(db, filter);

        var total = await q.CountAsync(ct);

        // The page is chosen before it is projected: in one SELECT, SQLite would compute the projection's counts for
        // every session and only then sort and cut.
        var pageIds = NewestFirst(q).Skip(page.Skip).Take(page.PageSize).Select(s => s.Id);
        var items = await ProjectSessions(db,
                NewestFirst(db.Sessions.AsNoTracking().Where(s => pageIds.Contains(s.Id))))
            .ToListAsync(ct);

        return new PagedResult<SessionSummaryDto>(items, page.Page, page.PageSize, total);
    }

    // SQLite orders NULLs last under DESC, so sessions with no start fall to the bottom.
    private static IQueryable<Entities.Session> NewestFirst(IQueryable<Entities.Session> q) =>
        q.OrderByDescending(s => s.StartedAt).ThenByDescending(s => s.Id);

    public async Task<int> CountSessionsAsync(string identifier, SessionFilter filter, CancellationToken ct = default)
    {
        if (!CanRead(identifier))
            return 0;

        await using var db = factory.Create(identifier);
        return await FilteredSessions(db, filter).CountAsync(ct);
    }

    // Shared filtered query behind GetSessionsAsync/CountSessionsAsync. Time window is on FirstEventAt, the earliest
    // event time (always present), so a session first seen mid-stream (null StartedAt) is not dropped; no window
    // returns all.
    private static IQueryable<Entities.Session> FilteredSessions(AnimalDbContext db, SessionFilter filter)
    {
        var q = db.Sessions.AsNoTracking();
        if (filter.Since is { } s)
            q = q.Where(x => x.FirstEventAt >= s);
        if (filter.IsAnalysisDeferred is { } d)
            q = q.Where(x => x.IsAnalysisDeferred == d);
        if (filter.RequireAnalyzedTrials)
            q = q.Where(x => x.AnalysisTrialCount > 0);
        if (filter.LongerThanSeconds is { } secs)
            q = q.Where(x => x.StartedAt != null && x.EndedAt != null && x.EndedAt > x.StartedAt.Value.AddSeconds(secs));

        if (filter.RequiresQualifyingTrial)
        {
            // Every flag narrows the same trial set, so all of them must hold on one trial (see SessionFilter).
            var trials = db.Trials.AsQueryable();
            if (filter.RequirePelletSeenTrial)
                trials = trials.Where(t => t.PelletSeenAt != null);
            if (filter.RequireAnimalSeenTrial)
                trials = trials.Where(t => t.AnimalSeenAt != null);
            if (filter.RequireRightHandSeenTrial)
                trials = trials.Where(t => t.RightHandSeenAt != null);
            if (filter.RequireReachesTrial)
                trials = trials.Where(t => t.IntertrialResult != null
                    && t.IntertrialResult.HandReachEvents.Any(r => r.Method == ReachEventMethod.RightHandCode));
            if (filter.AutoClampEvasion is { } evasion)
                trials = trials.Judge(db).Where(j => j.Evasion == evasion).Select(j => j.Trial);

            q = q.Where(x => trials.Any(t => t.SessionId == x.Id));
        }

        return q;
    }

    public async Task<SessionDetailDto?> GetSessionAsync(string identifier, string sessionId,
        SessionExpand expand, SortRequest trialSort, CancellationToken ct = default)
    {
        if (!CanRead(identifier))
            return null;

        await using var db = factory.Create(identifier);

        var sid = await db.Sessions.Where(x => x.Identifier == sessionId)
            .Select(x => (int?)x.Id).FirstOrDefaultAsync(ct);
        if (sid is null)
            return null;

        var s = await ProjectSessions(db, db.Sessions.AsNoTracking().Where(x => x.Id == sid.Value)).FirstAsync(ct);

        IReadOnlyList<TrialDto>? trials = null;
        if (expand.Trials)
        {
            var tq = TrialSort.Apply(db.Trials.AsNoTracking().Where(t => t.SessionId == sid.Value), trialSort);
            var rows = await tq.Judge(db).Select(ProjectTrial).ToListAsync(ct);
            trials = expand.TrialsRightHandReaches
                ? await WithRightHandReachesAsync(db, sid.Value, rows, ct)
                : rows;
        }

        IReadOnlyList<BatchAnalysisDto>? batches = null;
        if (expand.Batches)
        {
            batches = await db.BatchAnalyses.AsNoTracking().Where(b => b.SessionId == sid.Value)
                .OrderByDescending(b => b.StartedAt).ThenByDescending(b => b.Id)
                .Select(b => new BatchAnalysisDto(b.Identifier, b.StartedAt, b.EndedAt,
                    b.AnalysisTrialCount, b.FailedTrialCount))
                .ToListAsync(ct);
        }

        return new SessionDetailDto(s.Identifier, s.StartedAt, s.EndedAt, s.IsAnalysisDeferred,
            s.CaptureTrialCount, s.AnalysisTrialCount, s.FailedTrialCount, s.AutoClampEvasionCount,
            s.AutoClampUndeterminedCount, s.AutoClampAttemptCount, trials, batches);
    }

    public async Task<PagedResult<TrialDto>> GetTrialsAsync(string identifier, string sessionId,
        TrialFilter filter, SortRequest sort, PageRequest page, CancellationToken ct = default)
    {
        if (!CanRead(identifier))
            return PagedResult<TrialDto>.Empty(page.Page, page.PageSize);

        await using var db = factory.Create(identifier);

        var sid = await db.Sessions.Where(x => x.Identifier == sessionId)
            .Select(x => (int?)x.Id).FirstOrDefaultAsync(ct);
        if (sid is null)
            return PagedResult<TrialDto>.Empty(page.Page, page.PageSize);

        var q = FilteredTrials(db, sid.Value, filter);

        var total = await q.CountAsync(ct);

        var items = await TrialSort.Apply(q, sort)
            .Skip(page.Skip).Take(page.PageSize)
            .Judge(db).Select(ProjectTrial)
            .ToListAsync(ct);

        return new PagedResult<TrialDto>(items, page.Page, page.PageSize, total);
    }

    public async Task<int> CountTrialsAsync(string identifier, string sessionId, TrialFilter filter,
        CancellationToken ct = default)
    {
        if (!CanRead(identifier))
            return 0;

        await using var db = factory.Create(identifier);

        var sid = await db.Sessions.Where(x => x.Identifier == sessionId)
            .Select(x => (int?)x.Id).FirstOrDefaultAsync(ct);
        if (sid is null)
            return 0;

        return await FilteredTrials(db, sid.Value, filter).CountAsync(ct);
    }

    // Shared filtered query behind GetTrialsAsync/CountTrialsAsync (the count skips sorting/paging/projection).
    private static IQueryable<Entities.Trial> FilteredTrials(AnimalDbContext db, int sid, TrialFilter filter)
    {
        var q = db.Trials.AsNoTracking().Where(t => t.SessionId == sid);

        // analysisPerformed := Result present and not capture_only.
        if (filter.AnalysisPerformed is { } ap)
            q = ap
                ? q.Where(t => t.Result != null && t.Result != CaptureAnalysisResult.CaptureOnly)
                : q.Where(t => t.Result == null || t.Result == CaptureAnalysisResult.CaptureOnly);

        return q;
    }

    public async Task<TrialDto?> GetTrialAsync(string identifier, string sessionId, int trialId,
        bool expandRightHandReaches, CancellationToken ct = default)
    {
        if (!CanRead(identifier))
            return null;

        await using var db = factory.Create(identifier);

        var sid = await db.Sessions.Where(x => x.Identifier == sessionId)
            .Select(x => (int?)x.Id).FirstOrDefaultAsync(ct);
        if (sid is null)
            return null;

        var trial = await db.Trials.AsNoTracking()
            .Where(t => t.SessionId == sid.Value && t.Identifier == trialId)
            .Judge(db).Select(ProjectTrial)
            .FirstOrDefaultAsync(ct);

        if (trial is null || !expandRightHandReaches)
            return trial;

        return (await WithRightHandReachesAsync(db, sid.Value, [trial], ct))[0];
    }

    public async Task<PagedResult<BatchAnalysisDto>> GetBatchesAsync(string identifier, string sessionId,
        PageRequest page, CancellationToken ct = default)
    {
        if (!CanRead(identifier))
            return PagedResult<BatchAnalysisDto>.Empty(page.Page, page.PageSize);

        await using var db = factory.Create(identifier);

        var sid = await db.Sessions.Where(x => x.Identifier == sessionId)
            .Select(x => (int?)x.Id).FirstOrDefaultAsync(ct);
        if (sid is null)
            return PagedResult<BatchAnalysisDto>.Empty(page.Page, page.PageSize);

        var q = db.BatchAnalyses.AsNoTracking().Where(b => b.SessionId == sid.Value);

        var total = await q.CountAsync(ct);

        var items = await q
            .OrderByDescending(b => b.StartedAt).ThenByDescending(b => b.Id)
            .Skip(page.Skip).Take(page.PageSize)
            .Select(b => new BatchAnalysisDto(b.Identifier, b.StartedAt, b.EndedAt,
                b.AnalysisTrialCount, b.FailedTrialCount))
            .ToListAsync(ct);

        return new PagedResult<BatchAnalysisDto>(items, page.Page, page.PageSize, total);
    }

    public async Task<HeadFixationSource> GetHeadFixationSourceAsync(string identifier, DateTime fromUtc,
        DateTime toUtc, CancellationToken ct = default)
    {
        if (!CanRead(identifier))
            return HeadFixationSource.Empty;

        await using var db = factory.Create(identifier);

        // The window comparisons also drop rows with no EngagedAt/StartedAt: partial attempts and unplaceable trials.
        var attempts = await db.AutoClampAttempts.AsNoTracking()
            .Where(a => a.EngagedAt >= fromUtc && a.EngagedAt < toUtc)
            .OrderBy(a => a.EngagedAt).ThenBy(a => a.Id)
            .Select(a => new ClampAttemptRecord(a.Session != null ? a.Session.Identifier : null, a.EngagedAt!.Value,
                a.EngagedIntensity, a.ReleaseTonePlayedAt, a.ReleaseToneFrequency, a.ReleaseToneDuration,
                a.PreDisengagedAt, a.PreDisengageIntensity, a.DisengagedAt, a.DisengagedIntensity))
            .ToListAsync(ct);

        var trials = await db.Trials.AsNoTracking()
            .Where(t => t.StartedAt >= fromUtc && t.StartedAt < toUtc)
            .OrderBy(t => t.StartedAt).ThenBy(t => t.Id)
            .Select(t => new TrialTimingRecord(t.Session!.Identifier, t.Identifier, t.StartedAt!.Value,
                t.CaptureEndedAt, t.EndedAt))
            .ToListAsync(ct);

        return new HeadFixationSource(attempts, trials);
    }

    public async Task<AnimalDetailDto?> GetAnimalDetailAsync(string identifier, CancellationToken ct = default)
    {
        if (!CanRead(identifier))
            return null;

        await using var db = factory.Create(identifier);

        var history = await db.AnimalHistory.AsNoTracking()
            .OrderByDescending(h => h.OccurredAt).ThenByDescending(h => h.EventIndex).ThenByDescending(h => h.Id)
            .FirstOrDefaultAsync(ct);
        var total = await db.ReachStatusTotals.AsNoTracking()
            .OrderByDescending(r => r.OccurredAt).ThenByDescending(r => r.EventIndex).ThenByDescending(r => r.Id)
            .FirstOrDefaultAsync(ct);
        var day = await db.ReachStatusDays.AsNoTracking()
            .OrderByDescending(r => r.OccurredAt).ThenByDescending(r => r.EventIndex).ThenByDescending(r => r.Id)
            .FirstOrDefaultAsync(ct);

        // DB exists but carries nothing about this animal yet -> treat as absent for the detail endpoint.
        if (history is null && total is null && day is null)
            return null;

        // Notes live in the device registry, not this animal's database. Read after the presence check above, so a
        // notes-only registry row does not resurrect a detail response for an animal with no data of its own.
        var notes = await deviceStore.GetAnimalNotesAsync(identifier, ct);

        // Rolling 5-day total from the day table (aggregate -> null Day, like the total snapshot). Null when
        // there are no day rows to sum.
        var five = await ComputeFiveDayReachStatusAsync(db, null, ct);
        var fiveSnapshot = five.CurrentDay is null
            ? null
            : new ReachStatusSnapshotDto(five.Total.PelletsPresented, five.Total.PelletsConsumed,
                five.Total.Reaches, five.Total.SuccessfulReaches, null);

        return new AnimalDetailDto(
            identifier,
            history?.Name ?? "",
            notes.TrainerNotes,
            notes.BehaviorNote,
            history?.DcsSendX ?? 0,
            history?.DcsSendY ?? 0,
            history?.DcsSendZ ?? 0,
            history?.TargetYLimit,
            total is null
                ? null
                : new ReachStatusSnapshotDto(total.PelletsPresented, total.PelletsConsumed,
                    total.Reaches, total.SuccessfulReaches, null),
            day is null
                ? null
                : new ReachStatusSnapshotDto(day.PelletsPresented, day.PelletsConsumed,
                    day.Reaches, day.SuccessfulReaches, day.Day),
            fiveSnapshot);
    }

    public async Task<FiveDayReachStatus> LoadFiveDayReachStatusAsync(string identifier, DateOnly? anchorDay,
        CancellationToken ct = default)
    {
        if (!CanRead(identifier))
            return default;

        await using var db = factory.Create(identifier);
        return await ComputeFiveDayReachStatusAsync(db, anchorDay, ct);
    }

    // The 5-day window computation over an already-open context, shared by LoadFiveDayReachStatusAsync (its own
    // connection) and GetAnimalDetailAsync (reuses its connection).
    private static async Task<FiveDayReachStatus> ComputeFiveDayReachStatusAsync(AnimalDbContext db,
        DateOnly? anchorDay, CancellationToken ct)
    {
        // Anchor at the caller's day (a rollover), else the most recent stored day (selection). When null is
        // passed and the table is empty the query yields null and there is nothing to sum.
        var anchor = anchorDay ?? await db.ReachStatusDays.AsNoTracking()
            .Where(r => r.Day != null)
            .OrderByDescending(r => r.Day)
            .Select(r => r.Day)
            .FirstOrDefaultAsync(ct);

        if (anchor is not { } a)
            return default;

        var lo = a.AddDays(-4);

        // The window can hold many rows per day; keep only the latest per day in event order. Not max Id: a
        // historical insert gets a larger Id than the live rows after it.
        var rows = await db.ReachStatusDays.AsNoTracking()
            .Where(r => r.Day != null && r.Day >= lo && r.Day <= a)
            .Where(r => !db.ReachStatusDays.Any(n => n.Day == r.Day
                && (n.OccurredAt > r.OccurredAt
                    || (n.OccurredAt == r.OccurredAt && (n.EventIndex > r.EventIndex
                        || (n.EventIndex == r.EventIndex && n.Id > r.Id))))))
            .ToListAsync(ct);

        var current = default(ApiReachStatus);
        var prior = default(ApiReachStatus);
        foreach (var r in rows)
        {
            var counts = new ApiReachStatus
            {
                PelletsPresented = r.PelletsPresented,
                PelletsConsumed = r.PelletsConsumed,
                Reaches = r.Reaches,
                SuccessfulReaches = r.SuccessfulReaches
            };

            if (r.Day == a)
                current = counts;
            else
                prior = FiveDayReachStatus.Add(prior, counts);
        }

        return new FiveDayReachStatus(a, prior, current);
    }

    public async Task<AnimalReachStatusDto> GetReachStatusAsync(string identifier, DateOnly? deviceDay,
        CancellationToken ct = default)
    {
        if (!CanRead(identifier))
            return new AnimalReachStatusDto(null, null);

        await using var db = factory.Create(identifier);

        var total = await db.ReachStatusTotals.AsNoTracking()
            .OrderByDescending(r => r.OccurredAt).ThenByDescending(r => r.EventIndex).ThenByDescending(r => r.Id)
            .FirstOrDefaultAsync(ct);

        // Day portion only when the device day is known, and only the row for that exact day — a leftover row
        // from a previous day is not "today".
        Entities.ReachStatusDay? day = null;
        if (deviceDay is { } d)
            day = await db.ReachStatusDays.AsNoTracking()
                .Where(r => r.Day == d)
                .OrderByDescending(r => r.OccurredAt).ThenByDescending(r => r.EventIndex).ThenByDescending(r => r.Id)
            .FirstOrDefaultAsync(ct);

        return new AnimalReachStatusDto(
            total is null
                ? null
                : new ReachStatusSnapshotDto(total.PelletsPresented, total.PelletsConsumed,
                    total.Reaches, total.SuccessfulReaches, null),
            day is null
                ? null
                : new ReachStatusSnapshotDto(day.PelletsPresented, day.PelletsConsumed,
                    day.Reaches, day.SuccessfulReaches, day.Day));
    }

    // --- Reach status -------------------------------------------------------------------------------

    // Every change is computed against the snapshot in effect just before the event (the latest row before it in
    // event order), read inside the write gate. For a live event that is simply the newest row. A historical
    // insert that is not the newest row then repairs the carried-forward rows after it.
    public Task<WriteResult> AddReachStatusIfChangedAsync(string identifier, ApiReachStatus total,
        ApiReachStatus day, DateOnly? dayValue, EventIdentity evt, CancellationToken ct = default) =>
        WriteAsync(identifier, async () =>
        {
            if (!await EnsureAnimalDatabaseCoreAsync(identifier, ct))
                return WriteResult.Ok;

            await using var db = factory.Create(identifier);
            var conflicts = new List<string>();
            var t = evt.OccurredAt;
            var i = evt.EventIndex;

            var totalHit = await db.ReachStatusTotals.IgnoreQueryFilters()
                .FirstOrDefaultAsync(r => r.OccurredAt == t && r.EventIndex == i, ct);
            var dayHit = await db.ReachStatusDays.IgnoreQueryFilters()
                .FirstOrDefaultAsync(r => r.OccurredAt == t && r.EventIndex == i, ct);

            if (totalHit is not null)
                CompareCounts(conflicts, "ReachStatusTotal", evt, CountsOf(totalHit), total);
            if (dayHit is not null)
                CompareCounts(conflicts, "ReachStatusDay", evt, CountsOf(dayHit), day);

            if (conflicts.Count > 0)
                return WriteResult.From(conflicts);

            if (totalHit is null)
            {
                var baseline = await TotalBeforeAsync(db, evt, ct);
                if (baseline is null || !SameCounts(CountsOf(baseline), total))
                {
                    var row = new Entities.ReachStatusTotal { OccurredAt = t, EventIndex = i };
                    SetCounts(row, total);
                    db.ReachStatusTotals.Add(row);
                    await RepairTotalsAfterAsync(db, evt, total, ct);
                }
            }

            if (dayHit is null)
            {
                var baseline = await DayBeforeAsync(db, evt, ct);
                if (baseline is null || !SameCounts(CountsOf(baseline), day) || baseline.Day != dayValue)
                {
                    var row = new Entities.ReachStatusDay { OccurredAt = t, EventIndex = i, Day = dayValue };
                    SetCounts(row, day);
                    db.ReachStatusDays.Add(row);
                    await RepairDaysAfterAsync(db, evt, day, dayValue, ct);
                }
            }
            else if (dayHit.Day != dayValue)
            {
                // The day is derived from the DayPath; the counts are the snapshot's own content and stay.
                dayHit.Day = dayValue;
                await RepairDaysAfterAsync(db, evt, CountsOf(dayHit), dayValue, ct);
            }

            await db.SaveChangesAsync(ct);
            return WriteResult.Ok;
        }, ct);

    public Task<WriteResult> ApplyReachCountChangeAsync(string identifier, ReachCountScope scope,
        ReachCountField field, int count, DateOnly? day, EventIdentity evt, CancellationToken ct = default) =>
        WriteAsync(identifier, async () =>
        {
            if (!await EnsureAnimalDatabaseCoreAsync(identifier, ct))
                return WriteResult.Ok;

            await using var db = factory.Create(identifier);
            var t = evt.OccurredAt;
            var i = evt.EventIndex;

            if (scope == ReachCountScope.Total)
            {
                var hit = await db.ReachStatusTotals.IgnoreQueryFilters()
                    .FirstOrDefaultAsync(r => r.OccurredAt == t && r.EventIndex == i, ct);
                if (hit is not null)
                    return CompareCountChange("ReachStatusTotal", evt, hit.ChangedField, CountsOf(hit), field, count);

                // Totals never reset: carry the snapshot before the event forward and set the one changed column.
                var baseline = await TotalBeforeAsync(db, evt, ct);
                var current = baseline is null ? default : CountsOf(baseline);
                var updated = WithCount(current, field, count);
                if (SameCounts(current, updated))
                    return WriteResult.Ok;

                var row = new Entities.ReachStatusTotal { OccurredAt = t, EventIndex = i, ChangedField = field };
                SetCounts(row, updated);
                db.ReachStatusTotals.Add(row);
                await RepairTotalsAfterAsync(db, evt, updated, ct);

                await db.SaveChangesAsync(ct);
                return WriteResult.Ok;
            }

            // Day scope: the event's attribution day (caller-supplied) decides the row's Day. A day different from
            // the baseline's is a rollover — the producer resets its day counters, so the new day starts from zero
            // rather than carrying the previous day's columns forward. Fall back to the baseline's day when unknown.
            var dayBaseline = await DayBeforeAsync(db, evt, ct);
            var baselineDay = dayBaseline?.Day;
            var effectiveDay = day ?? baselineDay;
            var isNewDay = day is { } d && d != baselineDay;
            var dayBase = isNewDay || dayBaseline is null ? default : CountsOf(dayBaseline);

            var dayHit = await db.ReachStatusDays.IgnoreQueryFilters()
                .FirstOrDefaultAsync(r => r.OccurredAt == t && r.EventIndex == i, ct);
            if (dayHit is not null)
            {
                var result = CompareCountChange("ReachStatusDay", evt, dayHit.ChangedField, CountsOf(dayHit),
                    field, count);
                if (result.Conflict is not null || dayHit.Day == effectiveDay)
                    return result;

                // The attribution day is derived: take the event's, rebuild the row from its predecessor, and
                // repair the rows after it.
                var rebuilt = WithCount(dayBase, field, count);
                dayHit.Day = effectiveDay;
                SetCounts(dayHit, rebuilt);
                await RepairDaysAfterAsync(db, evt, rebuilt, effectiveDay, ct);

                await db.SaveChangesAsync(ct);
                return WriteResult.Ok;
            }

            var dayUpdated = WithCount(dayBase, field, count);

            // A new day must be recorded even if the counts coincide (mirrors AddReachStatusIfChangedAsync); within
            // a day, an unchanged column appends nothing.
            if (!isNewDay && SameCounts(dayBase, dayUpdated))
                return WriteResult.Ok;

            var dayRow = new Entities.ReachStatusDay
            {
                OccurredAt = t, EventIndex = i, ChangedField = field, Day = effectiveDay
            };
            SetCounts(dayRow, dayUpdated);
            db.ReachStatusDays.Add(dayRow);
            await RepairDaysAfterAsync(db, evt, dayUpdated, effectiveDay, ct);

            await db.SaveChangesAsync(ct);
            return WriteResult.Ok;
        }, ct);

    // A count change's content is its own column; the row's other columns are carried forward, so derived.
    private static WriteResult CompareCountChange(string table, EventIdentity evt, ReachCountField? storedField,
        ApiReachStatus stored, ReachCountField field, int count)
    {
        var conflicts = new List<string>();
        Conflicts.Compare(conflicts, table, evt, nameof(Entities.ReachStatusTotal.ChangedField), storedField,
            (ReachCountField?)field);
        Conflicts.Compare(conflicts, table, evt, field.ToString(), ValueOf(stored, field), count);
        return WriteResult.From(conflicts);
    }

    private static void CompareCounts(List<string> conflicts, string table, EventIdentity evt,
        ApiReachStatus stored, ApiReachStatus incoming)
    {
        foreach (var f in Enum.GetValues<ReachCountField>())
            Conflicts.Compare(conflicts, table, evt, f.ToString(), ValueOf(stored, f), ValueOf(incoming, f));
    }

    private static Task<Entities.ReachStatusTotal?> TotalBeforeAsync(AnimalDbContext db, EventIdentity evt,
        CancellationToken ct)
    {
        var t = evt.OccurredAt;
        var i = evt.EventIndex;
        return db.ReachStatusTotals.AsNoTracking()
            .Where(r => r.OccurredAt < t || (r.OccurredAt == t && r.EventIndex < i))
            .OrderByDescending(r => r.OccurredAt).ThenByDescending(r => r.EventIndex).ThenByDescending(r => r.Id)
            .FirstOrDefaultAsync(ct);
    }

    private static Task<Entities.ReachStatusDay?> DayBeforeAsync(AnimalDbContext db, EventIdentity evt,
        CancellationToken ct)
    {
        var t = evt.OccurredAt;
        var i = evt.EventIndex;
        return db.ReachStatusDays.AsNoTracking()
            .Where(r => r.OccurredAt < t || (r.OccurredAt == t && r.EventIndex < i))
            .OrderByDescending(r => r.OccurredAt).ThenByDescending(r => r.EventIndex).ThenByDescending(r => r.Id)
            .FirstOrDefaultAsync(ct);
    }

    private const int RepairPageSize = 100;

    // The rows after `from` were computed without it. Walk them in event order: a full snapshot (ChangedField
    // null) restates every column and stops the walk, as does a recomputed row equal to the stored one; any
    // other count-change row is recomputed from its predecessor with its own column kept. For a live write
    // there is no row after `from`, so this is one empty query.
    private static async Task RepairTotalsAfterAsync(AnimalDbContext db, EventIdentity from,
        ApiReachStatus fromCounts, CancellationToken ct)
    {
        var t = from.OccurredAt;
        var i = from.EventIndex;
        var previous = fromCounts;

        for (var skip = 0; ; skip += RepairPageSize)
        {
            var page = await db.ReachStatusTotals
                .Where(r => r.OccurredAt > t || (r.OccurredAt == t && r.EventIndex > i))
                .OrderBy(r => r.OccurredAt).ThenBy(r => r.EventIndex).ThenBy(r => r.Id)
                .Skip(skip).Take(RepairPageSize)
                .ToListAsync(ct);

            foreach (var row in page)
            {
                if (row.ChangedField is not { } field)
                    return;

                var recomputed = WithCount(previous, field, ValueOf(CountsOf(row), field));
                if (SameCounts(recomputed, CountsOf(row)))
                    return;

                SetCounts(row, recomputed);
                previous = recomputed;
            }

            if (page.Count < RepairPageSize)
                return;
        }
    }

    // As RepairTotalsAfterAsync, except that a row whose Day differs from its predecessor's is a rollover and
    // recomputes from a zero base. A successor whose attribution day was unknown took its baseline's day, which a
    // historical insert can change; that is only possible before any dayStarted or systemStatus, and accepted.
    private static async Task RepairDaysAfterAsync(AnimalDbContext db, EventIdentity from,
        ApiReachStatus fromCounts, DateOnly? fromDay, CancellationToken ct)
    {
        var t = from.OccurredAt;
        var i = from.EventIndex;
        var previous = fromCounts;
        var previousDay = fromDay;

        for (var skip = 0; ; skip += RepairPageSize)
        {
            var page = await db.ReachStatusDays
                .Where(r => r.OccurredAt > t || (r.OccurredAt == t && r.EventIndex > i))
                .OrderBy(r => r.OccurredAt).ThenBy(r => r.EventIndex).ThenBy(r => r.Id)
                .Skip(skip).Take(RepairPageSize)
                .ToListAsync(ct);

            foreach (var row in page)
            {
                if (row.ChangedField is not { } field)
                    return;

                var basis = row.Day != previousDay ? default : previous;
                var recomputed = WithCount(basis, field, ValueOf(CountsOf(row), field));
                if (SameCounts(recomputed, CountsOf(row)))
                    return;

                SetCounts(row, recomputed);
                previous = recomputed;
                previousDay = row.Day;
            }

            if (page.Count < RepairPageSize)
                return;
        }
    }

    private static ApiReachStatus WithCount(ApiReachStatus s, ReachCountField field, int count) => field switch
    {
        ReachCountField.PelletsPresented => s with { PelletsPresented = count },
        ReachCountField.PelletsConsumed => s with { PelletsConsumed = count },
        ReachCountField.Reaches => s with { Reaches = count },
        ReachCountField.SuccessfulReaches => s with { SuccessfulReaches = count },
        _ => s
    };

    private static int ValueOf(ApiReachStatus s, ReachCountField field) => field switch
    {
        ReachCountField.PelletsPresented => s.PelletsPresented,
        ReachCountField.PelletsConsumed => s.PelletsConsumed,
        ReachCountField.Reaches => s.Reaches,
        ReachCountField.SuccessfulReaches => s.SuccessfulReaches,
        _ => 0
    };

    private static ApiReachStatus CountsOf(Entities.ReachStatusTotal r) => new()
    {
        PelletsPresented = r.PelletsPresented,
        PelletsConsumed = r.PelletsConsumed,
        Reaches = r.Reaches,
        SuccessfulReaches = r.SuccessfulReaches
    };

    private static ApiReachStatus CountsOf(Entities.ReachStatusDay r) => new()
    {
        PelletsPresented = r.PelletsPresented,
        PelletsConsumed = r.PelletsConsumed,
        Reaches = r.Reaches,
        SuccessfulReaches = r.SuccessfulReaches
    };

    private static void SetCounts(Entities.ReachStatusTotal r, ApiReachStatus c)
    {
        r.PelletsPresented = c.PelletsPresented;
        r.PelletsConsumed = c.PelletsConsumed;
        r.Reaches = c.Reaches;
        r.SuccessfulReaches = c.SuccessfulReaches;
    }

    private static void SetCounts(Entities.ReachStatusDay r, ApiReachStatus c)
    {
        r.PelletsPresented = c.PelletsPresented;
        r.PelletsConsumed = c.PelletsConsumed;
        r.Reaches = c.Reaches;
        r.SuccessfulReaches = c.SuccessfulReaches;
    }

    private static bool SameCounts(ApiReachStatus a, ApiReachStatus b) =>
        a.PelletsPresented == b.PelletsPresented
        && a.PelletsConsumed == b.PelletsConsumed
        && a.Reaches == b.Reaches
        && a.SuccessfulReaches == b.SuccessfulReaches;

    // --- Ensure, don't assume -----------------------------------------------------------------------
    //
    // The first event we see may be midstream, and batch ids do not exist until analysis starts, so no write
    // may assume its related rows exist. Each ensure attaches the row (with nulls for whatever we missed) if
    // it is not already there.
    //
    // Nothing here saves. Rows are wired to their parents by NAVIGATION PROPERTY rather than by foreign-key
    // id, so EF orders the inserts and fills the keys in itself -- which lets an event that touches a
    // session, a trial and a batch persist all of it in ONE SaveChanges instead of one per row.
    //
    // A row that has just been added (and not yet saved) still has Id == 0, which is what IsUnsaved reads.
    // It also means there is nothing in the database to look up beneath it, so the lookups below are skipped
    // for a brand-new parent rather than issuing a query that cannot match.

    private static bool IsUnsaved(Entities.Session session) => session.Id == 0;

    private static bool IsUnsaved(Entities.BatchAnalysis batch) => batch.Id == 0;

    // `when` is the referencing event's time: FirstEventAt is the earliest of them, so a load that supplies an
    // earlier event after live ones lowers it.
    private static async Task<Entities.Session> EnsureSessionAsync(AnimalDbContext db, string sessionId,
        DateTime when, CancellationToken ct)
    {
        var session = await db.Sessions.FirstOrDefaultAsync(s => s.Identifier == sessionId, ct);

        if (session is null)
        {
            session = new Entities.Session { Identifier = sessionId, FirstEventAt = when };
            db.Sessions.Add(session);
        }
        else if (when < session.FirstEventAt)
        {
            session.FirstEventAt = when;
        }

        return session;
    }

    private static async Task<Entities.BatchAnalysis> EnsureBatchAsync(AnimalDbContext db,
        Entities.Session session, string batchId, CancellationToken ct)
    {
        // A batch only exists once its session does, so a brand-new session cannot have one yet.
        var batch = IsUnsaved(session)
            ? null
            : await db.BatchAnalyses.FirstOrDefaultAsync(b => b.Identifier == batchId, ct);

        if (batch is null)
        {
            batch = new Entities.BatchAnalysis { Identifier = batchId, Session = session };
            db.BatchAnalyses.Add(batch);
        }

        return batch;
    }

    private static async Task<Entities.Trial> EnsureTrialForEventAsync(AnimalDbContext db, string sessionId,
        int trialId, string? batchId, DateTime when, List<string> conflicts, CancellationToken ct)
    {
        var session = await EnsureSessionAsync(db, sessionId, when, ct);

        var trial = IsUnsaved(session)
            ? null
            : await db.Trials.FirstOrDefaultAsync(
                t => t.SessionId == session.Id && t.Identifier == trialId, ct);

        if (trial is null)
        {
            trial = new Entities.Trial { Identifier = trialId, Session = session };
            db.Trials.Add(trial);
        }

        if (string.IsNullOrWhiteSpace(batchId))
            return trial;

        // The batch row's creation is a first-reference side effect, so even an older event ensures it. Which
        // batch the trial points at is later-wins on BatchAnalysisAssignedAt.
        var batch = await EnsureBatchAsync(db, session, batchId, ct);

        switch (Compare(trial.BatchAnalysisAssignedAt, when))
        {
            case Order.Newer:
                trial.BatchAnalysis = batch;
                trial.BatchAnalysisAssignedAt = when;
                break;

            case Order.Same when IsUnsaved(batch) || trial.BatchAnalysisId != batch.Id:
                conflicts.Add(Conflicts.Describe("Trial", $"({sessionId}, {trialId})", "BatchAnalysis",
                    trial.BatchAnalysisId?.ToString(CultureInfo.InvariantCulture), batchId));
                break;
        }

        return trial;
    }

    // The attempt identified by an event: the one it opened, or for a partial attempt the first of its events.
    // Soft-deleted rows are included, so a deleted attempt is recognized and never recreated.
    private static Task<Entities.AutoClampAttempt?> FindAttemptAsync(AnimalDbContext db, EventIdentity evt,
        CancellationToken ct) =>
        db.AutoClampAttempts.IgnoreQueryFilters()
            .FirstOrDefaultAsync(a => a.OccurredAt == evt.OccurredAt && a.EventIndex == evt.EventIndex, ct);

    // The attempt open at the event's position: the session's latest attempt at or before the event in event
    // order, while it had not disengaged before the event. Position, not recency, so a past event never pairs
    // with a newer attempt; for a live event it is the session's newest attempt, as before. Attempts never span
    // sessions, so another session's attempt is never a candidate; unknown-session rows form their own group.
    private static async Task<Entities.AutoClampAttempt?> FindOpenAutoClampAttemptAsync(AnimalDbContext db,
        Entities.Session? session, EventIdentity evt, CancellationToken ct)
    {
        if (session is not null && IsUnsaved(session))
            return null;

        var inSession = session is null
            ? db.AutoClampAttempts.Where(a => a.SessionId == null)
            : db.AutoClampAttempts.Where(a => a.SessionId == session.Id);

        var t = evt.OccurredAt;
        var i = evt.EventIndex;

        var latest = await inSession
            .Where(a => a.OccurredAt < t || (a.OccurredAt == t && a.EventIndex <= i))
            .OrderByDescending(a => a.OccurredAt).ThenByDescending(a => a.EventIndex).ThenByDescending(a => a.Id)
            .FirstOrDefaultAsync(ct);

        return latest is not null && (latest.DisengagedAt is null || latest.DisengagedAt >= t) ? latest : null;
    }

    private enum Order { Newer, Older, Same }

    // Later-wins field families: strictly newer (or nothing stored) writes, strictly older is ignored, and an
    // equal time is the same event.
    private static Order Compare(DateTime? stored, DateTime when) =>
        stored is not { } s || when > s ? Order.Newer : when < s ? Order.Older : Order.Same;

    [LoggerMessage(Level = LogLevel.Warning, Message = "Rejected invalid animal identifier '{identifier}'.")]
    private partial void LogRejectedIdentifier(string identifier);

    [LoggerMessage(Level = LogLevel.Information, Message = "Animal database ready for '{identifier}'.")]
    private partial void LogAnimalDatabaseReady(string identifier);

    [LoggerMessage(Level = LogLevel.Warning, Message = "No Trial column mapped for event {kind}; nothing recorded.")]
    private partial void LogUnhandledTrialEvent(ApiEventKind kind);

    [LoggerMessage(Level = LogLevel.Warning, Message = "No auto-clamp column mapped for event {kind}; nothing recorded.")]
    private partial void LogUnhandledAutoClampEvent(ApiEventKind kind);

    [LoggerMessage(Level = LogLevel.Debug, Message = "{kind} arrived with no open auto-clamp attempt in session {sessionId}; recorded as a partial attempt.")]
    private partial void LogAutoClampEventWithoutOpenAttempt(ApiEventKind kind, string? sessionId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "{kind} belongs to soft-deleted auto-clamp attempt {attemptId}; nothing recorded.")]
    private partial void LogAutoClampAttemptDeleted(ApiEventKind kind, int attemptId);
}
