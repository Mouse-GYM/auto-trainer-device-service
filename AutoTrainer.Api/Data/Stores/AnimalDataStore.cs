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
}

// Every scalar an auto-clamp event can carry. None of the four events carries a session_id: SessionId is the
// caller's best-fit in-progress session, null when unknown.
public sealed record AutoClampEventValues(string? SessionId, DateTime When)
{
    public double? Intensity { get; init; }
    public double? Frequency { get; init; }
    public double? Duration { get; init; }
}

// Trials-by-session query filters. AnalysisPerformed is defined as: Result present and not capture_only (see
// GetTrialsAsync).
public readonly record struct TrialFilter(bool? AnalysisPerformed);

// Session list/count filters. All are optional and combine with AND. Since is on CreatedAt (null = no window).
//
// The four Require*Trial flags constrain a SINGLE trial: with several set, the session must contain at least one
// trial satisfying all of them at once, not one trial per flag. RequireReachesTrial means at least one right-hand
// hand reach, the same rows TrialDto.RightHandReachEventCount counts. False means "no constraint", never "must
// lack".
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
    double? LongerThanSeconds = null)
{
    public bool RequiresQualifyingTrial =>
        RequirePelletSeenTrial || RequireAnimalSeenTrial || RequireRightHandSeenTrial || RequireReachesTrial;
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
    Task<bool> EnsureAnimalDatabaseAsync(string identifier, CancellationToken ct = default);

    Task AddAnimalHistoryAsync(ApiAnimalStatus status, CancellationToken ct = default);

    Task ApplySessionStartedAsync(string identifier, string sessionId, DateTime when,
        bool isAnalysisDeferred, CancellationToken ct = default);

    // Applies the session-ended columns and returns the updated session's scalar summary. Null only when the
    // database can't be ensured.
    Task<SessionSummaryDto?> ApplySessionEndedAsync(string identifier, string sessionId, DateTime when,
        int captureTrialCount, int analysisTrialCount, int failedTrialCount, CancellationToken ct = default);

    Task ApplyBatchAnalysisStartedAsync(string identifier, string sessionId, string batchId,
        DateTime when, int analysisTrialCount, CancellationToken ct = default);

    Task ApplyBatchAnalysisEndedAsync(string identifier, string sessionId, string batchId,
        DateTime when, int analysisTrialCount, int failedTrialCount, CancellationToken ct = default);

    Task ApplyTrialEventAsync(string identifier, ApiEventKind kind, TrialEventValues values,
        CancellationToken ct = default);

    // AutoClampEngaged always opens a new attempt. The other three apply to the session's latest attempt while it is
    // still open; with none open they start a partial attempt rather than being dropped.
    Task ApplyAutoClampEventAsync(string identifier, ApiEventKind kind, AutoClampEventValues values,
        CancellationToken ct = default);

    // Writes the trial's whole intertrial analysis: the result row plus its three reach lists. A re-delivery
    // for the same trial replaces the previous result outright (see the implementation for why that delete is
    // hard rather than soft).
    Task ReplaceIntertrialResultAsync(string identifier, string sessionId, int trialId, string? batchId,
        IntertrialResponse responseData, CancellationToken ct = default);

    Task AddReachStatusIfChangedAsync(string identifier, ApiReachStatus total, ApiReachStatus day,
        DateOnly? dayValue, CancellationToken ct = default);

    // A single-column update to one of the reach-status tables (a *CountChanged event). `count` is the new
    // absolute value for that column; the row's other counts are carried forward from the most recent row. For
    // Day scope, `day` is the attribution day (the newer of the latest DayPath and DayStarted days) — a change
    // in it is a rollover, so the new day's other columns start at zero instead of carrying forward. Ignored for
    // Total scope.
    Task ApplyReachCountChangeAsync(string identifier, ReachCountScope scope, ReachCountField field,
        int count, DateOnly? day, CancellationToken ct = default);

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

    // Last-written reach status per animal, so the repeated systemStatus stream does not hit the database on
    // every message. Purely a performance cache — it tracks nothing but the newest row's values.
    private readonly ConcurrentDictionary<string, ReachStatusCache> _reachStatus = new();

    public async Task<bool> EnsureAnimalDatabaseAsync(string identifier, CancellationToken ct = default)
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

    public async Task AddAnimalHistoryAsync(ApiAnimalStatus status, CancellationToken ct = default)
    {
        if (!await EnsureAnimalDatabaseAsync(status.Identifier, ct))
            return;

        await using var db = factory.Create(status.Identifier);

        db.AnimalHistory.Add(new Entities.AnimalHistory
        {
            Identifier = status.Identifier,
            Name = status.Name ?? "",
            DcsSendX = status.DcsSendX,
            DcsSendY = status.DcsSendY,
            DcsSendZ = status.DcsSendZ,
            TargetYLimit = status.TargetYLimit
        });

        await db.SaveChangesAsync(ct);

        // Keep the device-level registry's name current (from .animalSelected/.animalUpdated).
        await deviceStore.SetAnimalNameAsync(status.Identifier, status.Name ?? "", ct);
    }

    // --- Session ------------------------------------------------------------------------------------

    public async Task ApplySessionStartedAsync(string identifier, string sessionId, DateTime when,
        bool isAnalysisDeferred, CancellationToken ct = default)
    {
        if (!await EnsureAnimalDatabaseAsync(identifier, ct))
            return;

        await using var db = factory.Create(identifier);

        var session = await EnsureSessionAsync(db, sessionId, ct);
        session.StartedAt = when;
        session.IsAnalysisDeferred = isAnalysisDeferred;

        await db.SaveChangesAsync(ct);
    }

    public async Task<SessionSummaryDto?> ApplySessionEndedAsync(string identifier, string sessionId, DateTime when,
        int captureTrialCount, int analysisTrialCount, int failedTrialCount, CancellationToken ct = default)
    {
        if (!await EnsureAnimalDatabaseAsync(identifier, ct))
            return null;

        await using var db = factory.Create(identifier);

        var session = await EnsureSessionAsync(db, sessionId, ct);
        session.EndedAt = when;
        session.CaptureTrialCount = captureTrialCount;
        session.AnalysisTrialCount = analysisTrialCount;
        session.FailedTrialCount = failedTrialCount;

        await db.SaveChangesAsync(ct);

        return new SessionSummaryDto(session.Identifier, session.StartedAt, session.EndedAt,
            session.IsAnalysisDeferred, session.CaptureTrialCount, session.AnalysisTrialCount,
            session.FailedTrialCount);
    }

    // --- Batch analysis -----------------------------------------------------------------------------

    public async Task ApplyBatchAnalysisStartedAsync(string identifier, string sessionId, string batchId,
        DateTime when, int analysisTrialCount, CancellationToken ct = default)
    {
        if (!await EnsureAnimalDatabaseAsync(identifier, ct))
            return;

        await using var db = factory.Create(identifier);

        var session = await EnsureSessionAsync(db, sessionId, ct);
        var batch = await EnsureBatchAsync(db, session, batchId, ct);

        batch.StartedAt = when;
        batch.AnalysisTrialCount = analysisTrialCount;

        await db.SaveChangesAsync(ct);
    }

    public async Task ApplyBatchAnalysisEndedAsync(string identifier, string sessionId, string batchId,
        DateTime when, int analysisTrialCount, int failedTrialCount, CancellationToken ct = default)
    {
        if (!await EnsureAnimalDatabaseAsync(identifier, ct))
            return;

        await using var db = factory.Create(identifier);

        var session = await EnsureSessionAsync(db, sessionId, ct);
        var batch = await EnsureBatchAsync(db, session, batchId, ct);

        batch.EndedAt = when;
        batch.AnalysisTrialCount = analysisTrialCount;   // Ended repeats it and is authoritative
        batch.FailedTrialCount = failedTrialCount;

        await db.SaveChangesAsync(ct);
    }

    // --- Trial --------------------------------------------------------------------------------------

    public async Task ApplyTrialEventAsync(string identifier, ApiEventKind kind, TrialEventValues values,
        CancellationToken ct = default)
    {
        if (!await EnsureAnimalDatabaseAsync(identifier, ct))
            return;

        await using var db = factory.Create(identifier);

        var trial = await EnsureTrialForEventAsync(db, values.SessionId, values.TrialId, values.BatchId, ct);

        switch (kind)
        {
            case ApiEventKind.TrialStarted:
                trial.StartedAt = values.When;
                trial.Reason = values.Reason;
                break;

            case ApiEventKind.TrialPelletPresented:
                trial.PelletPresentedAt = values.When;
                break;

            case ApiEventKind.TrialCaptureEnded:
                trial.CaptureEndedAt = values.When;
                break;

            case ApiEventKind.TrialEnded:
                trial.EndedAt = values.When;
                trial.Result = values.Result;
                break;

            // First-seen wins: these may fire more than once, and the first sighting is the one that counts.
            case ApiEventKind.TrialPelletSeen:
                trial.PelletSeenAt ??= values.When;
                break;

            case ApiEventKind.TrialAnimalSeen:
                trial.AnimalSeenAt ??= values.When;
                break;

            case ApiEventKind.TrialRightHandSeen:
                trial.RightHandSeenAt ??= values.When;
                break;

            // Record only what we see: an *Error sets ONLY its own column. The API docs say an error implies
            // its non-error counterpart, but that inference belongs to consumers, not to this capture layer.
            case ApiEventKind.IntertrialSegmentationBegin:
                trial.IntertrialSegmentationBeginAt = values.When;
                break;

            case ApiEventKind.IntertrialSegmentationEnd:
                trial.IntertrialSegmentationEndAt = values.When;
                break;

            case ApiEventKind.IntertrialSegmentationError:
                trial.IntertrialSegmentationError = values.Error;
                break;

            case ApiEventKind.IntertrialSegmentationSave:
                trial.IntertrialSegmentationSaveAt = values.When;
                trial.IntertrialSegmentationSaveLocation = values.Location;
                break;

            case ApiEventKind.IntertrialSegmentationSaveError:
                trial.IntertrialSegmentationSaveError = values.Error;
                break;

            case ApiEventKind.IntertrialDetectionBegin:
                trial.IntertrialDetectionBeginAt = values.When;
                break;

            case ApiEventKind.IntertrialDetectionEnd:
                trial.IntertrialDetectionEndAt = values.When;
                break;

            case ApiEventKind.IntertrialDetectionError:
                trial.IntertrialDetectionError = values.Error;
                break;

            case ApiEventKind.IntertrialDetectionSave:
                trial.IntertrialDetectionSaveAt = values.When;
                trial.IntertrialDetectionSaveLocation = values.Location;
                break;

            case ApiEventKind.IntertrialDetectionSaveError:
                trial.IntertrialDetectionSaveError = values.Error;
                break;

            // Last-seen wins. The docs allow multiple per trial, but in practice this is very nearly
            // impossible, so a single overwriting column is enough.
            case ApiEventKind.IntertrialPelletShift:
                trial.IntertrialPelletShift = values.PelletShiftJson;
                break;

            default:
                LogUnhandledTrialEvent(kind);
                break;
        }

        await db.SaveChangesAsync(ct);
    }

    public async Task ApplyAutoClampEventAsync(string identifier, ApiEventKind kind, AutoClampEventValues values,
        CancellationToken ct = default)
    {
        if (kind is not (ApiEventKind.AutoClampEngaged or ApiEventKind.AutoClampPlayReleaseTone
            or ApiEventKind.AutoClampPreDisengage or ApiEventKind.AutoClampDisengaged))
        {
            LogUnhandledAutoClampEvent(kind);
            return;
        }

        if (!await EnsureAnimalDatabaseAsync(identifier, ct))
            return;

        await using var db = factory.Create(identifier);

        var session = string.IsNullOrWhiteSpace(values.SessionId)
            ? null
            : await EnsureSessionAsync(db, values.SessionId, ct);

        var attempt = kind == ApiEventKind.AutoClampEngaged
            ? null
            : await FindOpenAutoClampAttemptAsync(db, session, ct);

        if (attempt is null)
        {
            if (kind != ApiEventKind.AutoClampEngaged)
                LogAutoClampEventWithoutOpenAttempt(kind, values.SessionId);

            attempt = new Entities.AutoClampAttempt { Session = session };
            db.AutoClampAttempts.Add(attempt);
        }

        switch (kind)
        {
            case ApiEventKind.AutoClampEngaged:
                attempt.EngagedAt = values.When;
                attempt.EngagedIntensity = values.Intensity;
                break;

            case ApiEventKind.AutoClampPlayReleaseTone when attempt.ReleaseTonePlayedAt is null:
                attempt.ReleaseTonePlayedAt = values.When;
                attempt.ReleaseToneFrequency = values.Frequency;
                attempt.ReleaseToneDuration = values.Duration;
                break;

            case ApiEventKind.AutoClampPreDisengage when attempt.PreDisengagedAt is null:
                attempt.PreDisengagedAt = values.When;
                attempt.PreDisengageIntensity = values.Intensity;
                break;

            case ApiEventKind.AutoClampDisengaged:
                attempt.DisengagedAt = values.When;
                attempt.DisengagedIntensity = values.Intensity;
                break;
        }

        await db.SaveChangesAsync(ct);
    }

    // --- Intertrial result --------------------------------------------------------------------------

    public async Task ReplaceIntertrialResultAsync(string identifier, string sessionId, int trialId,
        string? batchId, IntertrialResponse responseData, CancellationToken ct = default)
    {
        if (!await EnsureAnimalDatabaseAsync(identifier, ct))
            return;

        await using var db = factory.Create(identifier);

        var trial = await EnsureTrialForEventAsync(db, sessionId, trialId, batchId, ct);

        // intertrialResponse carries the trial's whole analysis, so a re-delivery replaces rather than appends.
        // A trial we just created has no result to replace (and no Id to query by yet).
        var existingId = trial.Id == 0
            ? null
            : await db.IntertrialResults.IgnoreQueryFilters()
                .Where(r => r.TrialId == trial.Id).Select(r => (int?)r.Id).FirstOrDefaultAsync(ct);

        // Null on the first write, so the common path keeps the implicit SaveChanges transaction it has today.
        // On a replacement the deletes and the insert below must commit together: ExecuteDeleteAsync commits
        // immediately, so without this an insert failure would leave the trial with NO result after its durable
        // one had already been destroyed. ExecuteDeleteAsync joins the ambient transaction automatically.
        await using var tx = existingId is null ? null : await db.Database.BeginTransactionAsync(ct);

        if (existingId is { } id)
        {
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
    }

    // Parents are wired by NAVIGATION, never by id, so EF orders the inserts and the whole graph still lands in
    // one SaveChanges even though the result has no key yet.
    private static TReach ToReachRow<TReach>(ReachEvent source, Entities.IntertrialResult result)
        where TReach : Entities.ReachEventBase, new() => new()
        {
            IntertrialResult = result,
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
    private static readonly Expression<Func<Entities.Trial, TrialDto>> ProjectTrial = t => new TrialDto(
        t.Identifier, t.BatchAnalysis != null ? t.BatchAnalysis.Identifier : null, t.Reason, t.Result,
        t.StartedAt, t.PelletPresentedAt, t.PelletSeenAt, t.AnimalSeenAt, t.RightHandSeenAt, t.CaptureEndedAt,
        t.EndedAt, t.IntertrialSegmentationBeginAt, t.IntertrialSegmentationEndAt, t.IntertrialSegmentationError,
        t.IntertrialSegmentationSaveAt, t.IntertrialSegmentationSaveLocation, t.IntertrialSegmentationSaveError,
        t.IntertrialDetectionBeginAt, t.IntertrialDetectionEndAt, t.IntertrialDetectionError,
        t.IntertrialDetectionSaveAt, t.IntertrialDetectionSaveLocation, t.IntertrialDetectionSaveError,
        t.IntertrialPelletShift,
        t.IntertrialResult != null
            ? t.IntertrialResult.HandReachEvents.Count(r => r.Method == ReachEventMethod.RightHandCode)
            : 0,
        t.RawReachEvents.Count,
        t.IntertrialResult != null ? t.IntertrialResult.HandReachEvents.Count : 0,
        t.IntertrialResult != null ? t.IntertrialResult.OtherReachEvents.Count : 0,
        t.IntertrialResult != null ? (int?)t.IntertrialResult.FoodConsumed : null,
        t.IntertrialResult != null ? (int?)t.IntertrialResult.SuccessfulReaches : null,
        t.IntertrialResult != null ? (int?)t.IntertrialResult.TotalReaches : null,
        t.IntertrialResult != null ? t.IntertrialResult.RhMaxVpList : null,
        null);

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
                Dto = new ReachEventDto(r.Id, r.CreatedAt, r.IntertrialResult.TrialId, r.Method, r.Outcome,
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
        var q = set.Where(r => r.CreatedAt >= since);
        if (methods.Length > 0) q = q.Where(r => methods.Contains(r.Method));
        if (outcomes.Length > 0) q = q.Where(r => outcomes.Contains(r.Outcome));
        return q;
    }

    private static IQueryable<T> PageReaches<T>(IQueryable<T> q, PageRequest page)
        where T : Entities.ReachEventBase =>
        q.OrderByDescending(r => r.CreatedAt).ThenByDescending(r => r.Id).Skip(page.Skip).Take(page.PageSize);

    // Two projections rather than one: ReachEventDto.TrialId comes off RawReachEvent's own column, while the
    // other two tables have no such column and reach the trial through their result -- an extra join, which is
    // why RawReachEvent does not go through the generic one.
    private static readonly Expression<Func<Entities.RawReachEvent, ReachEventDto>> ProjectRawReach = r =>
        new ReachEventDto(r.Id, r.CreatedAt, r.TrialId, r.Method, r.Outcome, r.FirstFrame, r.LastFrame,
            r.MaxFrame, r.DelaySincePresented);

    private static Expression<Func<T, ReachEventDto>> ProjectChildReach<T>() where T : Entities.ReachEventBase =>
        r => new ReachEventDto(r.Id, r.CreatedAt, r.IntertrialResult!.TrialId, r.Method, r.Outcome,
            r.FirstFrame, r.LastFrame, r.MaxFrame, r.DelaySincePresented);

    public async Task<PagedResult<IntertrialResultRecordDto>> GetIntertrialResultsAsync(string identifier,
        DateTime since, PageRequest page, CancellationToken ct = default)
    {
        if (!CanRead(identifier))
            return PagedResult<IntertrialResultRecordDto>.Empty(page.Page, page.PageSize);

        await using var db = factory.Create(identifier);

        var q = db.IntertrialResults.AsNoTracking().Where(r => r.CreatedAt >= since);

        var total = await q.CountAsync(ct);

        var items = await q.OrderByDescending(r => r.CreatedAt).ThenByDescending(r => r.Id)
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
        return await db.IntertrialResults.AsNoTracking().Where(r => r.CreatedAt >= since).CountAsync(ct);
    }

    private static readonly Expression<Func<Entities.IntertrialResult, IntertrialResultRecordDto>>
        ProjectIntertrialResult = r => new IntertrialResultRecordDto(r.Id, r.CreatedAt,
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

        // Sort by StartedAt desc (SQLite orders NULLs last under DESC — no-start sessions fall to the bottom).
        var items = await q
            .OrderByDescending(s => s.StartedAt).ThenByDescending(s => s.Id)
            .Skip(page.Skip).Take(page.PageSize)
            .Select(s => new SessionSummaryDto(s.Identifier, s.StartedAt, s.EndedAt, s.IsAnalysisDeferred,
                s.CaptureTrialCount, s.AnalysisTrialCount, s.FailedTrialCount))
            .ToListAsync(ct);

        return new PagedResult<SessionSummaryDto>(items, page.Page, page.PageSize, total);
    }

    public async Task<int> CountSessionsAsync(string identifier, SessionFilter filter, CancellationToken ct = default)
    {
        if (!CanRead(identifier))
            return 0;

        await using var db = factory.Create(identifier);
        return await FilteredSessions(db, filter).CountAsync(ct);
    }

    // Shared filtered query behind GetSessionsAsync/CountSessionsAsync. Time window is on CreatedAt (always
    // present) so a session first seen mid-stream (null StartedAt) is not dropped; no window returns all.
    private static IQueryable<Entities.Session> FilteredSessions(AnimalDbContext db, SessionFilter filter)
    {
        var q = db.Sessions.AsNoTracking();
        if (filter.Since is { } s)
            q = q.Where(x => x.CreatedAt >= s);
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

        var s = await db.Sessions.AsNoTracking().FirstOrDefaultAsync(x => x.Identifier == sessionId, ct);
        if (s is null)
            return null;

        IReadOnlyList<TrialDto>? trials = null;
        if (expand.Trials)
        {
            var tq = TrialSort.Apply(db.Trials.AsNoTracking().Where(t => t.SessionId == s.Id), trialSort);
            var rows = await tq.Select(ProjectTrial).ToListAsync(ct);
            trials = expand.TrialsRightHandReaches
                ? await WithRightHandReachesAsync(db, s.Id, rows, ct)
                : rows;
        }

        IReadOnlyList<BatchAnalysisDto>? batches = null;
        if (expand.Batches)
        {
            batches = await db.BatchAnalyses.AsNoTracking().Where(b => b.SessionId == s.Id)
                .OrderByDescending(b => b.StartedAt).ThenByDescending(b => b.Id)
                .Select(b => new BatchAnalysisDto(b.Identifier, b.StartedAt, b.EndedAt,
                    b.AnalysisTrialCount, b.FailedTrialCount))
                .ToListAsync(ct);
        }

        return new SessionDetailDto(s.Identifier, s.StartedAt, s.EndedAt, s.IsAnalysisDeferred,
            s.CaptureTrialCount, s.AnalysisTrialCount, s.FailedTrialCount, trials, batches);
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
            .Select(ProjectTrial)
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
            .Select(ProjectTrial)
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
            .OrderByDescending(h => h.CreatedAt).ThenByDescending(h => h.Id).FirstOrDefaultAsync(ct);
        var total = await db.ReachStatusTotals.AsNoTracking()
            .OrderByDescending(r => r.CreatedAt).ThenByDescending(r => r.Id).FirstOrDefaultAsync(ct);
        var day = await db.ReachStatusDays.AsNoTracking()
            .OrderByDescending(r => r.CreatedAt).ThenByDescending(r => r.Id).FirstOrDefaultAsync(ct);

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

        // The window can hold many rows per day; keep only the latest (max Id) per day, then load those rows.
        var latestIds = await db.ReachStatusDays.AsNoTracking()
            .Where(r => r.Day != null && r.Day >= lo && r.Day <= a)
            .GroupBy(r => r.Day!.Value)
            .Select(g => g.Max(r => r.Id))
            .ToListAsync(ct);

        var rows = await db.ReachStatusDays.AsNoTracking()
            .Where(r => latestIds.Contains(r.Id))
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
            .OrderByDescending(r => r.CreatedAt).ThenByDescending(r => r.Id).FirstOrDefaultAsync(ct);

        // Day portion only when the device day is known, and only the row for that exact day — a leftover row
        // from a previous day is not "today".
        Entities.ReachStatusDay? day = null;
        if (deviceDay is { } d)
            day = await db.ReachStatusDays.AsNoTracking()
                .Where(r => r.Day == d)
                .OrderByDescending(r => r.CreatedAt).ThenByDescending(r => r.Id).FirstOrDefaultAsync(ct);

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

    public async Task AddReachStatusIfChangedAsync(string identifier, ApiReachStatus total,
        ApiReachStatus day, DateOnly? dayValue, CancellationToken ct = default)
    {
        if (!await EnsureAnimalDatabaseAsync(identifier, ct))
            return;

        await using var db = factory.Create(identifier);

        var cache = _reachStatus.TryGetValue(identifier, out var cached)
            ? cached
            : await LoadReachStatusCacheAsync(db, ct);

        var totalChanged = cache.Total is not { } t || !SameCounts(t, total);
        var dayChanged = cache.Day is not { } d || !SameCounts(d, day) || cache.DayValue != dayValue;

        if (!totalChanged && !dayChanged)
        {
            _reachStatus[identifier] = cache;
            return;
        }

        if (totalChanged)
        {
            db.ReachStatusTotals.Add(new Entities.ReachStatusTotal
            {
                PelletsPresented = total.PelletsPresented,
                PelletsConsumed = total.PelletsConsumed,
                Reaches = total.Reaches,
                SuccessfulReaches = total.SuccessfulReaches
            });
        }

        if (dayChanged)
        {
            db.ReachStatusDays.Add(new Entities.ReachStatusDay
            {
                PelletsPresented = day.PelletsPresented,
                PelletsConsumed = day.PelletsConsumed,
                Reaches = day.Reaches,
                SuccessfulReaches = day.SuccessfulReaches,
                Day = dayValue
            });
        }

        await db.SaveChangesAsync(ct);

        _reachStatus[identifier] = new ReachStatusCache(
            totalChanged ? total : cache.Total,
            dayChanged ? day : cache.Day,
            dayChanged ? dayValue : cache.DayValue);
    }

    public async Task ApplyReachCountChangeAsync(string identifier, ReachCountScope scope, ReachCountField field,
        int count, DateOnly? day, CancellationToken ct = default)
    {
        if (!await EnsureAnimalDatabaseAsync(identifier, ct))
            return;

        await using var db = factory.Create(identifier);

        var cache = _reachStatus.TryGetValue(identifier, out var cached)
            ? cached
            : await LoadReachStatusCacheAsync(db, ct);

        if (scope == ReachCountScope.Total)
        {
            // Totals never reset: carry the latest snapshot forward and set the one changed column.
            var current = cache.Total ?? default;
            var updated = WithCount(current, field, count);
            if (SameCounts(current, updated))
            {
                _reachStatus[identifier] = cache;
                return;
            }

            db.ReachStatusTotals.Add(new Entities.ReachStatusTotal
            {
                PelletsPresented = updated.PelletsPresented,
                PelletsConsumed = updated.PelletsConsumed,
                Reaches = updated.Reaches,
                SuccessfulReaches = updated.SuccessfulReaches
            });

            await db.SaveChangesAsync(ct);
            _reachStatus[identifier] = cache with { Total = updated };
            return;
        }

        // Day scope: the event's attribution day (caller-supplied) decides the row's Day. A day different from
        // the last one is a rollover — the producer resets its day counters, so the new day starts from zero
        // rather than carrying the previous day's columns forward. Fall back to the cached day when unknown.
        var effectiveDay = day ?? cache.DayValue;
        var isNewDay = day is { } d && d != cache.DayValue;

        var dayBase = isNewDay ? default : cache.Day ?? default;
        var dayUpdated = WithCount(dayBase, field, count);

        // A new day must be recorded even if the counts coincide (mirrors AddReachStatusIfChangedAsync); within a
        // day, an unchanged column appends nothing.
        if (!isNewDay && SameCounts(dayBase, dayUpdated))
        {
            _reachStatus[identifier] = cache;
            return;
        }

        db.ReachStatusDays.Add(new Entities.ReachStatusDay
        {
            PelletsPresented = dayUpdated.PelletsPresented,
            PelletsConsumed = dayUpdated.PelletsConsumed,
            Reaches = dayUpdated.Reaches,
            SuccessfulReaches = dayUpdated.SuccessfulReaches,
            Day = effectiveDay
        });

        await db.SaveChangesAsync(ct);
        _reachStatus[identifier] = cache with { Day = dayUpdated, DayValue = effectiveDay };
    }

    private static ApiReachStatus WithCount(ApiReachStatus s, ReachCountField field, int count) => field switch
    {
        ReachCountField.PelletsPresented => s with { PelletsPresented = count },
        ReachCountField.PelletsConsumed => s with { PelletsConsumed = count },
        ReachCountField.Reaches => s with { Reaches = count },
        ReachCountField.SuccessfulReaches => s with { SuccessfulReaches = count },
        _ => s
    };

    private static async Task<ReachStatusCache> LoadReachStatusCacheAsync(AnimalDbContext db, CancellationToken ct)
    {
        var total = await db.ReachStatusTotals
            .AsNoTracking()
            .OrderByDescending(r => r.CreatedAt).ThenByDescending(r => r.Id)
            .FirstOrDefaultAsync(ct);

        var day = await db.ReachStatusDays
            .AsNoTracking()
            .OrderByDescending(r => r.CreatedAt).ThenByDescending(r => r.Id)
            .FirstOrDefaultAsync(ct);

        return new ReachStatusCache(
            total is null ? null : new ApiReachStatus
            {
                PelletsPresented = total.PelletsPresented,
                PelletsConsumed = total.PelletsConsumed,
                Reaches = total.Reaches,
                SuccessfulReaches = total.SuccessfulReaches
            },
            day is null ? null : new ApiReachStatus
            {
                PelletsPresented = day.PelletsPresented,
                PelletsConsumed = day.PelletsConsumed,
                Reaches = day.Reaches,
                SuccessfulReaches = day.SuccessfulReaches
            },
            day?.Day);
    }

    private static bool SameCounts(ApiReachStatus a, ApiReachStatus b) =>
        a.PelletsPresented == b.PelletsPresented
        && a.PelletsConsumed == b.PelletsConsumed
        && a.Reaches == b.Reaches
        && a.SuccessfulReaches == b.SuccessfulReaches;

    private sealed record ReachStatusCache(ApiReachStatus? Total, ApiReachStatus? Day, DateOnly? DayValue);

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

    private static async Task<Entities.Session> EnsureSessionAsync(AnimalDbContext db, string sessionId,
        CancellationToken ct)
    {
        var session = await db.Sessions.FirstOrDefaultAsync(s => s.Identifier == sessionId, ct);

        if (session is null)
        {
            session = new Entities.Session { Identifier = sessionId };
            db.Sessions.Add(session);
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
        int trialId, string? batchId, CancellationToken ct)
    {
        var session = await EnsureSessionAsync(db, sessionId, ct);

        var trial = IsUnsaved(session)
            ? null
            : await db.Trials.FirstOrDefaultAsync(
                t => t.SessionId == session.Id && t.Identifier == trialId, ct);

        if (trial is null)
        {
            trial = new Entities.Trial { Identifier = trialId, Session = session };
            db.Trials.Add(trial);
        }

        // This event may be the FIRST sight of the batch: attach it and point the trial at it.
        if (!string.IsNullOrWhiteSpace(batchId))
            trial.BatchAnalysis = await EnsureBatchAsync(db, session, batchId, ct);

        return trial;
    }

    // Only the session's LATEST attempt is a candidate, and only while it is open: an attempt superseded by a second
    // Engaged stays incomplete, so a later closing event must not reach back and close it. Attempts never span
    // sessions, so another session's attempt is never a candidate; unknown-session rows form their own group.
    private static async Task<Entities.AutoClampAttempt?> FindOpenAutoClampAttemptAsync(AnimalDbContext db,
        Entities.Session? session, CancellationToken ct)
    {
        if (session is not null && IsUnsaved(session))
            return null;

        var inSession = session is null
            ? db.AutoClampAttempts.Where(a => a.SessionId == null)
            : db.AutoClampAttempts.Where(a => a.SessionId == session.Id);

        var latest = await inSession.OrderByDescending(a => a.Id).FirstOrDefaultAsync(ct);

        return latest is { DisengagedAt: null } ? latest : null;
    }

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
}
