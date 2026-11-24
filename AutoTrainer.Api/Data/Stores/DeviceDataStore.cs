using AutoTrainer.Api.ApiTypes;
using AutoTrainer.Api.Contracts;
using AutoTrainer.Api.Endpoints;
using AutoTrainer.Api.Models;
using Entities = AutoTrainer.Api.Data.Entities;

namespace AutoTrainer.Api.Data.Stores;

// The device registry's notes for one animal: the free-text TrainerNotes column plus the newest entry in the
// animal's behavior-note log (null when the log is empty).
public sealed record AnimalNotes(string TrainerNotes, NoteDto? BehaviorNote)
{
    public static readonly AnimalNotes Empty = new("", null);
}

public enum NoteWriteOutcome { Ok, NoSuchAnimal, NoSuchNote, NotAuthor }

// Note is set only when Outcome is Ok, and is null for a delete.
public readonly record struct NoteWriteResult(NoteWriteOutcome Outcome, NoteDto? Note);

// Ordering for both note logs. Newest-first is the default; ?sort=createdAt asks for the reverse.
public static class NoteSort
{
    public const string CreatedAt = "createdAt";

    public static bool IsSupported(SortRequest sort) => !sort.HasSort || sort.Is(CreatedAt);

    public static IOrderedQueryable<T> Apply<T>(IQueryable<T> q, SortRequest sort) where T : Entities.AuditableEntity =>
        sort.Is(CreatedAt) && !sort.Descending
            ? q.OrderBy(n => n.CreatedAt).ThenBy(n => n.Id)
            : q.OrderByDescending(n => n.CreatedAt).ThenByDescending(n => n.Id);
}

public interface IDeviceDataStore
{
    Task InitializeAsync(CancellationToken ct = default);
    Task AddSystemConfigurationAsync(ApiSystemConfiguration config, CancellationToken ct = default);

    // The device's own note log, newest-first by default. Soft-deleted notes are filtered out.
    Task<PagedResult<NoteDto>> GetSystemNotesAsync(SortRequest sort, PageRequest page, CancellationToken ct = default);

    // The newest surviving system note, or null when the log is empty. What the live model carries.
    Task<NoteDto?> GetLatestSystemNoteAsync(CancellationToken ct = default);

    // NotAuthor when the actor is neither the note's author nor allowed to manage any note; nothing is written.
    Task<NoteDto> AddSystemNoteAsync(string body, string authorId, CancellationToken ct = default);
    Task<NoteWriteResult> EditSystemNoteAsync(int noteId, string body, NoteActor actor, CancellationToken ct = default);
    Task<NoteWriteResult> DeleteSystemNoteAsync(int noteId, NoteActor actor, CancellationToken ct = default);

    // Record one alarm/detector event, once per event identity. A repeat with different content is a conflict.
    Task<WriteResult> AddAlarmHistoryAsync(ApiAlarmStatus status, EventIdentity evt, CancellationToken ct = default);
    Task<WriteResult> AddDetectorHistoryAsync(ApiDetectorStatus status, EventIdentity evt,
        CancellationToken ct = default);

    // One row per emergency event, identified by (occurredAt, eventIndex). Both return the primary key of the row
    // -- the notification rendezvous stamps by that id, never by a query. notificationSentAt is non-null only when
    // the notification for this event was already published before the write ran, in which case the row is
    // written already-stamped rather than updated afterwards.
    //
    // A repeat of an event already stored returns that row's id, fills its NotificationSentAt from a supplied
    // stamp when the row has none (an existing stamp is never replaced), and reports a conflict when the reason
    // or alarms differ. The same identity stored as the other kind is a conflict with a null id; nothing changes.
    Task<(int? Id, string? Conflict)> AddEmergencyStopAsync(ApiEmergencyStopPayload payload, DateTime occurredAt,
        long eventIndex, DateTime? notificationSentAt = null, CancellationToken ct = default);
    Task<(int? Id, string? Conflict)> AddEmergencyResumeAsync(ApiEmergencyResumePayload payload,
        DateTime occurredAt, long eventIndex, DateTime? notificationSentAt = null, CancellationToken ct = default);

    // Stamps one specific row, identified by the primary key returned from the insert. Returns false when
    // the row does not exist or is already stamped. Never throws for a miss.
    Task<bool> MarkNotificationSentAsync(int id, DateTime sentAt, CancellationToken ct = default);

    // Paged, time-windowed, type-filtered reads for the REST query API. An empty alarmIds/detectorIds means
    // "no type filter". Newest-first by observation time.
    // isEnabled is null for "either". These are history rows, so it selects observations recorded while the
    // alarm/detector was in that state -- not what is enabled right now (see GET /device for current state).
    Task<PagedResult<AlarmDto>> GetAlarmsAsync(DateTime since, ApiAlarmKind[] alarmIds, bool? isEnabled,
        PageRequest page, CancellationToken ct = default);
    Task<PagedResult<DetectorDto>> GetDetectorsAsync(DateTime since, ApiDetectorKind[] detectorIds, bool? isEnabled,
        PageRequest page, CancellationToken ct = default);

    // Windowed on OccurredAt (the producer's event time, and the indexed column) rather than on the row's
    // write time. An empty kinds array means "both stop and resume". Newest-first.
    //
    // The reason filters are per-direction because the two enums are separate types that share integer
    // values, so a code only identifies a reason once the kind is known. Each empty array means "any reason
    // of that kind"; the caller is responsible for not combining a stop-reason filter with a resume-kind
    // filter, which would match nothing.
    Task<PagedResult<EmergencyDto>> GetEmergenciesAsync(DateTime since, ApiEventKind[] kinds,
        ApiEmergencyStopReason[] stopReasons, ApiEmergencyResumeReason[] resumeReasons, PageRequest page,
        CancellationToken ct = default);

    // The flat cross-animal registry list: a single indexed query on the device database, no per-animal files.
    Task<IReadOnlyList<AnimalDto>> GetAnimalsAsync(CancellationToken ct = default);

    // Ensure the device-level registry has a row for this animal (created when its per-animal database is
    // first created). No-op if it is already registered; does not touch the name.
    Task RegisterAnimalAsync(string identifier, CancellationToken ct = default);

    // Takes the name from the animal's latest history row (`evt` is that row's identity); writes only for a row
    // later than the one the current name came from. Creates the registry row if missing; a soft-deleted
    // registry row is left alone.
    Task SetAnimalNameAsync(string identifier, string name, EventIdentity evt, CancellationToken ct = default);

    Task AddEventLoadRunAsync(Entities.EventLoadRun run, CancellationToken ct = default);

    // The newest persisted GetConfiguration response, or null when none is stored.
    Task<ApiSystemConfiguration?> GetLatestSystemConfigurationAsync(CancellationToken ct = default);

    // One animal's behavior-note log. Null when the animal has no registry row, which the endpoint reports as
    // 404 -- distinct from a registered animal with an empty log, which is an empty page.
    Task<PagedResult<NoteDto>?> GetBehaviorNotesAsync(string identifier, SortRequest sort, PageRequest page,
        CancellationToken ct = default);

    // The registry notes for one animal. An animal can be selected before anything registers it, so no row is
    // not an error: it yields AnimalNotes.Empty, the same way an unwritten count reads as zero.
    Task<AnimalNotes> GetAnimalNotesAsync(string identifier, CancellationToken ct = default);

    // The behavior-note writes. NoSuchAnimal when the animal has no registry row -- unlike RegisterAnimalAsync /
    // SetAnimalNameAsync these deliberately do NOT create one, so a typo'd identifier cannot mint a phantom
    // animal that then shows up in GET /animals. NotAuthor when the actor is neither the note's author nor allowed
    // to manage any note; nothing is written.
    Task<NoteWriteResult> AddBehaviorNoteAsync(string identifier, string body, string authorId,
        CancellationToken ct = default);
    Task<NoteWriteResult> EditBehaviorNoteAsync(string identifier, int noteId, string body, NoteActor actor,
        CancellationToken ct = default);
    Task<NoteWriteResult> DeleteBehaviorNoteAsync(string identifier, int noteId, NoteActor actor,
        CancellationToken ct = default);
}

public partial class DeviceDataStore(
    IDbContextFactory<DeviceDbContext> factory,
    ILogger<DeviceDataStore> logger) : IDeviceDataStore
{
    private readonly ILogger<DeviceDataStore> _logger = logger;

    // A historical load and live ingestion write in the same process. Each history write's identity check and
    // insert (and each registry-name provenance check and update) must not interleave with another such write.
    private readonly SemaphoreSlim _historyGate = new(1, 1);

    private async Task<T> GatedAsync<T>(Func<Task<T>> write, CancellationToken ct)
    {
        await _historyGate.WaitAsync(ct);
        try
        {
            return await write();
        }
        finally
        {
            _historyGate.Release();
        }
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        LogMigratingDatabase();
        await using var db = await factory.CreateDbContextAsync(ct);
        await db.Database.MigrateAsync(ct);

        LogDatabaseReady();
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Migrating device database...")]
    private partial void LogMigratingDatabase();

    [LoggerMessage(Level = LogLevel.Information, Message = "Device database ready.")]
    private partial void LogDatabaseReady();

    // The raw string is still persisted; this only flags that the producer sent something the enum does not
    // cover yet, so a new reason gets noticed instead of being silently flattened to Unknown.
    [LoggerMessage(Level = LogLevel.Warning, Message = "Unrecognized {kind} reason '{reason}'; stored as Unknown.")]
    private partial void LogUnknownEmergencyReason(ApiEventKind kind, string reason);

    [LoggerMessage(Level = LogLevel.Debug, Message = "No unstamped emergency history row {id}; notification stamp skipped.")]
    private partial void LogNotificationStampSkipped(int id);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not read stored ActiveAlarms '{json}'; reported as empty.")]
    private partial void LogUnreadableActiveAlarms(string json);

    public async Task AddSystemConfigurationAsync(ApiSystemConfiguration config, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        db.SystemConfigurations.Add(new Entities.SystemConfiguration
        {
            ApplicationVersion = config.ApplicationVersion,
            DeviceId = config.DeviceId,
            ConfigurationLocation = config.ConfigurationLocation,
            DataLocation = config.DataLocation,
            AnimalLocation = config.AnimalLocation,
            LogLocation = config.LogLocation,
            InferenceModel = config.InferenceModel
        });

        await db.SaveChangesAsync(ct);
    }

    public async Task<PagedResult<NoteDto>> GetSystemNotesAsync(SortRequest sort, PageRequest page,
        CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var q = db.SystemNotes.AsNoTracking();
        var total = await q.CountAsync(ct);

        var items = await NoteSort.Apply(q, sort)
            .Skip(page.Skip).Take(page.PageSize)
            .Select(n => new NoteDto(n.Id, n.Body, n.AuthorId, n.AdminActionId, n.CreatedAt, n.UpdatedAt))
            .ToListAsync(ct);

        return new PagedResult<NoteDto>(items, page.Page, page.PageSize, total);
    }

    public async Task<NoteDto?> GetLatestSystemNoteAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        return await db.SystemNotes.AsNoTracking()
            .OrderByDescending(n => n.CreatedAt).ThenByDescending(n => n.Id)
            .Select(n => new NoteDto(n.Id, n.Body, n.AuthorId, n.AdminActionId, n.CreatedAt, n.UpdatedAt))
            .FirstOrDefaultAsync(ct);
    }

    public async Task<NoteDto> AddSystemNoteAsync(string body, string authorId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var row = new Entities.SystemNote { Body = body, AuthorId = authorId };
        db.SystemNotes.Add(row);
        await db.SaveChangesAsync(ct);

        // Built after the save, so the timestamps are the ones ApplyAudit just stamped.
        return new NoteDto(row.Id, row.Body, row.AuthorId, row.AdminActionId, row.CreatedAt, row.UpdatedAt);
    }

    public async Task<NoteWriteResult> EditSystemNoteAsync(int noteId, string body, NoteActor actor,
        CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        // Tracked, not AsNoTracking: this is the row being written. The soft-delete query filter applies, so a
        // deleted note reads as absent.
        var row = await db.SystemNotes.FirstOrDefaultAsync(n => n.Id == noteId, ct);

        if (row is null)
            return new NoteWriteResult(NoteWriteOutcome.NoSuchNote, null);

        if (!NoteOwnership.TryAuthorize(row.AuthorId, actor, out var adminActionId))
            return new NoteWriteResult(NoteWriteOutcome.NotAuthor, null);

        // A same-body edit is a successful no-op that does not bump UpdatedAt, matching SetAnimalNameAsync -- so it
        // neither records nor clears an admin action.
        if (row.Body != body)
        {
            row.Body = body;
            row.AdminActionId = adminActionId;
            await db.SaveChangesAsync(ct);
        }

        return new NoteWriteResult(NoteWriteOutcome.Ok,
            new NoteDto(row.Id, row.Body, row.AuthorId, row.AdminActionId, row.CreatedAt, row.UpdatedAt));
    }

    public async Task<NoteWriteResult> DeleteSystemNoteAsync(int noteId, NoteActor actor,
        CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var row = await db.SystemNotes.FirstOrDefaultAsync(n => n.Id == noteId, ct);

        // The row is already filtered out once deleted, so a second delete is a 404 -- deliberately not idempotent.
        if (row is null)
            return new NoteWriteResult(NoteWriteOutcome.NoSuchNote, null);

        if (!NoteOwnership.TryAuthorize(row.AuthorId, actor, out var adminActionId))
            return new NoteWriteResult(NoteWriteOutcome.NotAuthor, null);

        // ApplyAudit converts the delete to a Modified row with a DeletedAt stamp, which also persists AdminActionId.
        row.AdminActionId = adminActionId;
        db.Remove(row);
        await db.SaveChangesAsync(ct);

        return new NoteWriteResult(NoteWriteOutcome.Ok, null);
    }

    public Task<WriteResult> AddAlarmHistoryAsync(ApiAlarmStatus status, EventIdentity evt,
        CancellationToken ct = default) => GatedAsync(async () =>
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var existing = await db.AlarmHistory.IgnoreQueryFilters()
            .FirstOrDefaultAsync(a => a.OccurredAt == evt.OccurredAt && a.EventIndex == evt.EventIndex, ct);

        if (existing is not null)
        {
            var conflicts = new List<string>();
            Conflicts.Compare(conflicts, "AlarmHistory", evt, nameof(existing.AlarmId), existing.AlarmId, status.AlarmId);
            Conflicts.Compare(conflicts, "AlarmHistory", evt, nameof(existing.IsActive), existing.IsActive, status.IsActive);
            Conflicts.Compare(conflicts, "AlarmHistory", evt, nameof(existing.IsEnabled), existing.IsEnabled, status.IsEnabled);
            Conflicts.Compare(conflicts, "AlarmHistory", evt, nameof(existing.IsAutoResumeEnabled),
                existing.IsAutoResumeEnabled, status.IsAutoResumeEnabled);
            Conflicts.Compare(conflicts, "AlarmHistory", evt, nameof(existing.IsStopCondition),
                existing.IsStopCondition, status.IsStopCondition);
            return WriteResult.From(conflicts);
        }

        db.AlarmHistory.Add(new Entities.AlarmHistory
        {
            AlarmId = status.AlarmId,
            IsActive = status.IsActive,
            IsEnabled = status.IsEnabled,
            IsAutoResumeEnabled = status.IsAutoResumeEnabled,
            IsStopCondition = status.IsStopCondition,
            OccurredAt = evt.OccurredAt,
            EventIndex = evt.EventIndex
        });

        await db.SaveChangesAsync(ct);
        return WriteResult.Ok;
    }, ct);

    public Task<WriteResult> AddDetectorHistoryAsync(ApiDetectorStatus status, EventIdentity evt,
        CancellationToken ct = default) => GatedAsync(async () =>
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var existing = await db.DetectorHistory.IgnoreQueryFilters()
            .FirstOrDefaultAsync(d => d.OccurredAt == evt.OccurredAt && d.EventIndex == evt.EventIndex, ct);

        if (existing is not null)
        {
            var conflicts = new List<string>();
            Conflicts.Compare(conflicts, "DetectorHistory", evt, nameof(existing.DetectorId),
                existing.DetectorId, status.DetectorId);
            Conflicts.Compare(conflicts, "DetectorHistory", evt, nameof(existing.IsActive), existing.IsActive, status.IsActive);
            Conflicts.Compare(conflicts, "DetectorHistory", evt, nameof(existing.IsEnabled), existing.IsEnabled, status.IsEnabled);
            return WriteResult.From(conflicts);
        }

        db.DetectorHistory.Add(new Entities.DetectorHistory
        {
            DetectorId = status.DetectorId,
            IsActive = status.IsActive,
            IsEnabled = status.IsEnabled,
            OccurredAt = evt.OccurredAt,
            EventIndex = evt.EventIndex
        });

        await db.SaveChangesAsync(ct);
        return WriteResult.Ok;
    }, ct);

    public Task<(int? Id, string? Conflict)> AddEmergencyStopAsync(ApiEmergencyStopPayload payload,
        DateTime occurredAt, long eventIndex, DateTime? notificationSentAt = null, CancellationToken ct = default)
    {
        var reasonId = EmergencyStopReasons.From(payload.ReasonCode, payload.Reason);

        if (reasonId == ApiEmergencyStopReason.Unknown)
            LogUnknownEmergencyReason(ApiEventKind.EmergencyStop, payload.Reason);

        return AddEmergencyAsync(new Entities.EmergencyStopHistory
        {
            Kind = ApiEventKind.EmergencyStop,
            OccurredAt = occurredAt,
            EventIndex = eventIndex,
            StopReasonId = reasonId,
            ReasonText = payload.Reason,
            // The ints, not the List<ApiAlarmKind>: the stored format must not depend on whether a
            // JsonStringEnumConverter is ever added to JsonDefaults.CamelCase.
            ActiveAlarms = JsonSerializer.Serialize(payload.ActiveAlarms.Select(a => (int)a)),
            NotificationSentAt = notificationSentAt
        }, ct);
    }

    public Task<(int? Id, string? Conflict)> AddEmergencyResumeAsync(ApiEmergencyResumePayload payload,
        DateTime occurredAt, long eventIndex, DateTime? notificationSentAt = null, CancellationToken ct = default)
    {
        var reasonId = EmergencyResumeReasons.From(payload.ReasonCode, payload.Reason);

        if (reasonId == ApiEmergencyResumeReason.Unknown)
            LogUnknownEmergencyReason(ApiEventKind.EmergencyResume, payload.Reason);

        return AddEmergencyAsync(new Entities.EmergencyStopHistory
        {
            Kind = ApiEventKind.EmergencyResume,
            OccurredAt = occurredAt,
            EventIndex = eventIndex,
            ResumeReasonId = reasonId,
            ReasonText = payload.Reason,
            ActiveAlarms = null,   // the resume payload has no such field; null distinguishes it from "[]"
            NotificationSentAt = notificationSentAt
        }, ct);
    }

    // Stop and resume rows share the table, so Kind is content, not identity. NotificationSentAt is rendezvous
    // state, not content: a live copy whose notification went out after a load already wrote the row still
    // records its stamp, but an existing stamp is never replaced.
    private Task<(int? Id, string? Conflict)> AddEmergencyAsync(Entities.EmergencyStopHistory incoming,
        CancellationToken ct) => GatedAsync<(int?, string?)>(async () =>
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var existing = await db.EmergencyStopHistory.IgnoreQueryFilters()
            .FirstOrDefaultAsync(r => r.OccurredAt == incoming.OccurredAt && r.EventIndex == incoming.EventIndex, ct);

        if (existing is null)
        {
            db.EmergencyStopHistory.Add(incoming);
            await db.SaveChangesAsync(ct);
            return (incoming.Id, null);
        }

        var evt = new EventIdentity(incoming.OccurredAt, incoming.EventIndex);
        var conflicts = new List<string>();

        Conflicts.Compare(conflicts, "EmergencyStopHistory", evt, nameof(existing.Kind), existing.Kind, incoming.Kind);
        if (conflicts.Count > 0)
            return (null, conflicts[0]);

        Conflicts.Compare(conflicts, "EmergencyStopHistory", evt, nameof(existing.StopReasonId),
            existing.StopReasonId, incoming.StopReasonId);
        Conflicts.Compare(conflicts, "EmergencyStopHistory", evt, nameof(existing.ResumeReasonId),
            existing.ResumeReasonId, incoming.ResumeReasonId);
        Conflicts.Compare(conflicts, "EmergencyStopHistory", evt, nameof(existing.ReasonText),
            existing.ReasonText, incoming.ReasonText);
        Conflicts.Compare(conflicts, "EmergencyStopHistory", evt, nameof(existing.ActiveAlarms),
            existing.ActiveAlarms, incoming.ActiveAlarms);

        if (incoming.NotificationSentAt is { } sentAt && existing.NotificationSentAt is null)
        {
            existing.NotificationSentAt = sentAt;
            await db.SaveChangesAsync(ct);
        }

        return (existing.Id, WriteResult.From(conflicts).Conflict);
    }, ct);

    public async Task<bool> MarkNotificationSentAsync(int id, DateTime sentAt, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var row = await db.EmergencyStopHistory.FirstOrDefaultAsync(r => r.Id == id, ct);

        // Missing or already stamped: leave the original sentAt alone, so re-submitting is a no-op.
        if (row is null || row.NotificationSentAt is not null)
        {
            LogNotificationStampSkipped(id);
            return false;
        }

        row.NotificationSentAt = sentAt;
        await db.SaveChangesAsync(ct);

        return true;
    }

    public async Task<PagedResult<AlarmDto>> GetAlarmsAsync(DateTime since, ApiAlarmKind[] alarmIds,
        bool? isEnabled, PageRequest page, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var q = db.AlarmHistory.AsNoTracking().Where(a => a.OccurredAt >= since);
        if (alarmIds.Length > 0)
            q = q.Where(a => alarmIds.Contains(a.AlarmId));   // filter on the canonical AlarmId

        if (isEnabled is { } enabled)
            q = q.Where(a => a.IsEnabled == enabled);

        var total = await q.CountAsync(ct);

        var items = await q
            .OrderByDescending(a => a.OccurredAt).ThenByDescending(a => a.EventIndex).ThenByDescending(a => a.Id)
            .Skip(page.Skip).Take(page.PageSize)
            .Select(a => new AlarmDto(a.Id, a.OccurredAt, a.AlarmId, a.IsActive, a.IsEnabled,
                a.IsAutoResumeEnabled, a.IsStopCondition))
            .ToListAsync(ct);

        return new PagedResult<AlarmDto>(items, page.Page, page.PageSize, total);
    }

    public async Task<PagedResult<DetectorDto>> GetDetectorsAsync(DateTime since, ApiDetectorKind[] detectorIds,
        bool? isEnabled, PageRequest page, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var q = db.DetectorHistory.AsNoTracking().Where(d => d.OccurredAt >= since);
        if (detectorIds.Length > 0)
            q = q.Where(d => detectorIds.Contains(d.DetectorId));

        if (isEnabled is { } enabled)
            q = q.Where(d => d.IsEnabled == enabled);

        var total = await q.CountAsync(ct);

        var items = await q
            .OrderByDescending(d => d.OccurredAt).ThenByDescending(d => d.EventIndex).ThenByDescending(d => d.Id)
            .Skip(page.Skip).Take(page.PageSize)
            .Select(d => new DetectorDto(d.Id, d.OccurredAt, d.DetectorId, d.IsActive, d.IsEnabled))
            .ToListAsync(ct);

        return new PagedResult<DetectorDto>(items, page.Page, page.PageSize, total);
    }

    public async Task<PagedResult<EmergencyDto>> GetEmergenciesAsync(DateTime since, ApiEventKind[] kinds,
        ApiEmergencyStopReason[] stopReasons, ApiEmergencyResumeReason[] resumeReasons, PageRequest page,
        CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var q = db.EmergencyStopHistory.AsNoTracking().Where(r => r.OccurredAt >= since);
        if (kinds.Length > 0)
            q = q.Where(r => kinds.Contains(r.Kind));

        // Only one of these is ever populated (a code is meaningless without a kind), but they are applied
        // independently so the store stays honest about what it was asked for.
        if (stopReasons.Length > 0)
            q = q.Where(r => r.StopReasonId != null && stopReasons.Contains(r.StopReasonId.Value));

        if (resumeReasons.Length > 0)
            q = q.Where(r => r.ResumeReasonId != null && resumeReasons.Contains(r.ResumeReasonId.Value));

        var total = await q.CountAsync(ct);

        // ActiveAlarms is stored as JSON, which cannot be deserialized inside the query, so the rows are
        // projected to their columns first and turned into DTOs in memory.
        var rows = await q
            .OrderByDescending(r => r.OccurredAt).ThenByDescending(r => r.EventIndex).ThenByDescending(r => r.Id)
            .Skip(page.Skip).Take(page.PageSize)
            .Select(r => new
            {
                r.Id,
                r.OccurredAt,
                r.Kind,
                r.StopReasonId,
                r.ResumeReasonId,
                r.ReasonText,
                r.ActiveAlarms,
                r.NotificationSentAt
            })
            .ToListAsync(ct);

        var items = rows
            .Select(r => new EmergencyDto(r.Id, r.OccurredAt, r.Kind, r.StopReasonId, r.ResumeReasonId,
                r.ReasonText, ParseActiveAlarms(r.ActiveAlarms), r.NotificationSentAt))
            .ToList();

        return new PagedResult<EmergencyDto>(items, page.Page, page.PageSize, total);
    }

    // Null (a resume row) stays null on the wire. A row written by an older build, or hand-edited, could hold
    // something unparseable -- report no alarms rather than failing the whole page for it.
    private IReadOnlyList<ApiAlarmKind>? ParseActiveAlarms(string? json)
    {
        if (json is null)
            return null;

        try
        {
            return JsonSerializer.Deserialize<List<ApiAlarmKind>>(json) ?? [];
        }
        catch (JsonException)
        {
            LogUnreadableActiveAlarms(json);
            return [];
        }
    }

    public async Task<IReadOnlyList<AnimalDto>> GetAnimalsAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        return await db.Animals
            .AsNoTracking()
            .OrderBy(a => a.Name).ThenBy(a => a.Identifier)
            .Select(a => new AnimalDto(a.Id, a.Identifier, a.Name, a.TrainerNotes,
                db.BehaviorNotes.Where(n => n.AnimalId == a.Id)
                    .OrderByDescending(n => n.CreatedAt).ThenByDescending(n => n.Id)
                    .Select(n => new NoteDto(n.Id, n.Body, n.AuthorId, n.AdminActionId, n.CreatedAt, n.UpdatedAt))
                    .FirstOrDefault(),
                a.CreatedAt, a.UpdatedAt))
            .ToListAsync(ct);
    }

    public async Task RegisterAnimalAsync(string identifier, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        if (await db.Animals.AnyAsync(a => a.Identifier == identifier, ct))
            return;

        db.Animals.Add(new Entities.Animal { Identifier = identifier });
        await db.SaveChangesAsync(ct);
    }

    public Task SetAnimalNameAsync(string identifier, string name, EventIdentity evt,
        CancellationToken ct = default) => GatedAsync(async () =>
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        // IgnoreQueryFilters: a removed animal stays removed, and inserting a second row would trip the unique
        // Identifier index, which counts tombstones.
        var animal = await db.Animals.IgnoreQueryFilters().FirstOrDefaultAsync(a => a.Identifier == identifier, ct);

        if (animal is null)
        {
            db.Animals.Add(new Entities.Animal
            {
                Identifier = identifier, Name = name, NameOccurredAt = evt.OccurredAt, NameEventIndex = evt.EventIndex
            });
        }
        else if (animal.DeletedAt is not null)
        {
            return true;
        }
        else
        {
            var isLater = animal.NameOccurredAt is not { } t || animal.NameEventIndex is not { } i
                || evt.OccurredAt > t || (evt.OccurredAt == t && evt.EventIndex > i);
            if (!isLater)
                return true;

            if (animal.Name != name)
                animal.Name = name;
            animal.NameOccurredAt = evt.OccurredAt;
            animal.NameEventIndex = evt.EventIndex;
        }

        await db.SaveChangesAsync(ct);
        return true;
    }, ct);

    public async Task AddEventLoadRunAsync(Entities.EventLoadRun run, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        db.EventLoadRuns.Add(run);
        await db.SaveChangesAsync(ct);
    }

    public async Task<ApiSystemConfiguration?> GetLatestSystemConfigurationAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var row = await db.SystemConfigurations.AsNoTracking().OrderByDescending(c => c.Id).FirstOrDefaultAsync(ct);

        return row is null
            ? null
            : new ApiSystemConfiguration
            {
                ApplicationVersion = row.ApplicationVersion,
                DeviceId = row.DeviceId,
                ConfigurationLocation = row.ConfigurationLocation,
                DataLocation = row.DataLocation,
                AnimalLocation = row.AnimalLocation,
                LogLocation = row.LogLocation,
                InferenceModel = row.InferenceModel
            };
    }

    public async Task<PagedResult<NoteDto>?> GetBehaviorNotesAsync(string identifier, SortRequest sort,
        PageRequest page, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var animalId = await ResolveAnimalIdAsync(db, identifier, ct);
        if (animalId == 0)
            return null;

        var q = db.BehaviorNotes.AsNoTracking().Where(n => n.AnimalId == animalId);
        var total = await q.CountAsync(ct);

        var items = await NoteSort.Apply(q, sort)
            .Skip(page.Skip).Take(page.PageSize)
            .Select(n => new NoteDto(n.Id, n.Body, n.AuthorId, n.AdminActionId, n.CreatedAt, n.UpdatedAt))
            .ToListAsync(ct);

        return new PagedResult<NoteDto>(items, page.Page, page.PageSize, total);
    }

    public async Task<AnimalNotes> GetAnimalNotesAsync(string identifier, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var row = await db.Animals.AsNoTracking()
            .Where(a => a.Identifier == identifier)
            .Select(a => new { a.Id, a.TrainerNotes })
            .FirstOrDefaultAsync(ct);

        if (row is null)
            return AnimalNotes.Empty;

        var note = await db.BehaviorNotes.AsNoTracking()
            .Where(n => n.AnimalId == row.Id)
            .OrderByDescending(n => n.CreatedAt).ThenByDescending(n => n.Id)
            .Select(n => new NoteDto(n.Id, n.Body, n.AuthorId, n.AdminActionId, n.CreatedAt, n.UpdatedAt))
            .FirstOrDefaultAsync(ct);

        return new AnimalNotes(row.TrainerNotes, note);
    }

    public async Task<NoteWriteResult> AddBehaviorNoteAsync(string identifier, string body, string authorId,
        CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var animalId = await ResolveAnimalIdAsync(db, identifier, ct);
        if (animalId == 0)
            return new NoteWriteResult(NoteWriteOutcome.NoSuchAnimal, null);

        var row = new Entities.BehaviorNote { AnimalId = animalId, Body = body, AuthorId = authorId };
        db.BehaviorNotes.Add(row);
        await db.SaveChangesAsync(ct);

        return new NoteWriteResult(NoteWriteOutcome.Ok,
            new NoteDto(row.Id, row.Body, row.AuthorId, row.AdminActionId, row.CreatedAt, row.UpdatedAt));
    }

    public async Task<NoteWriteResult> EditBehaviorNoteAsync(string identifier, int noteId, string body,
        NoteActor actor, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var animalId = await ResolveAnimalIdAsync(db, identifier, ct);
        if (animalId == 0)
            return new NoteWriteResult(NoteWriteOutcome.NoSuchAnimal, null);

        // Scoped to the resolved animal, so a note id belonging to another animal is NoSuchNote rather than an
        // edit of somebody else's log.
        var row = await db.BehaviorNotes.FirstOrDefaultAsync(n => n.Id == noteId && n.AnimalId == animalId, ct);

        if (row is null)
            return new NoteWriteResult(NoteWriteOutcome.NoSuchNote, null);

        if (!NoteOwnership.TryAuthorize(row.AuthorId, actor, out var adminActionId))
            return new NoteWriteResult(NoteWriteOutcome.NotAuthor, null);

        if (row.Body != body)
        {
            row.Body = body;
            row.AdminActionId = adminActionId;
            await db.SaveChangesAsync(ct);
        }

        return new NoteWriteResult(NoteWriteOutcome.Ok,
            new NoteDto(row.Id, row.Body, row.AuthorId, row.AdminActionId, row.CreatedAt, row.UpdatedAt));
    }

    public async Task<NoteWriteResult> DeleteBehaviorNoteAsync(string identifier, int noteId, NoteActor actor,
        CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        var animalId = await ResolveAnimalIdAsync(db, identifier, ct);
        if (animalId == 0)
            return new NoteWriteResult(NoteWriteOutcome.NoSuchAnimal, null);

        var row = await db.BehaviorNotes.FirstOrDefaultAsync(n => n.Id == noteId && n.AnimalId == animalId, ct);

        if (row is null)
            return new NoteWriteResult(NoteWriteOutcome.NoSuchNote, null);

        if (!NoteOwnership.TryAuthorize(row.AuthorId, actor, out var adminActionId))
            return new NoteWriteResult(NoteWriteOutcome.NotAuthor, null);

        row.AdminActionId = adminActionId;
        db.Remove(row);
        await db.SaveChangesAsync(ct);

        return new NoteWriteResult(NoteWriteOutcome.Ok, null);
    }

    // The registry key for an identifier, or 0 when there is no row. The soft-delete query filter hides a
    // deleted animal, which is the intended "unknown animal" answer. Never creates the row -- a typo'd
    // identifier must not mint a phantom animal.
    private static Task<int> ResolveAnimalIdAsync(DeviceDbContext db, string identifier, CancellationToken ct) =>
        db.Animals.AsNoTracking()
            .Where(a => a.Identifier == identifier)
            .Select(a => a.Id)
            .FirstOrDefaultAsync(ct);
}
