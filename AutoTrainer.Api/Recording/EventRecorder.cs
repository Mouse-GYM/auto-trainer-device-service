using AutoTrainer.Api.ApiTypes;
using AutoTrainer.Api.Contracts;
using AutoTrainer.Api.Data;
using AutoTrainer.Api.Data.Stores;

namespace AutoTrainer.Api.Recording;

// NotificationSentAt is live only: the operator notification for this emergency went out before the row was
// written, so the row is written already stamped.
public sealed record RecordedEvent(ApiEventKind Kind, object? Payload, EventIdentity Identity)
{
    public DateTime? NotificationSentAt { get; init; }
}

public enum RecordOutcome { Recorded, NotStored, NoAnimal, NoPayload, Conflict, Failed }

public sealed record RecordResult(RecordOutcome Outcome)
{
    public SessionSummaryDto? SessionSummary { get; init; }

    // The emergency history row's id; null on a kind conflict.
    public int? EmergencyRowId { get; init; }

    public string? Conflict { get; init; }
}

public interface IEventRecorder
{
    Task<RecordResult> RecordAsync(RecordedEvent evt, RecordingContext context, CancellationToken ct = default);
}

// Every store write an event causes, by kind: the one recording path the live device and the event-file loader
// share. It touches neither the live model nor SignalR. Store failures are caught and logged; cancellation
// propagates.
public sealed partial class EventRecorder(IAnimalDataStore animalStore, IDeviceDataStore deviceStore,
    ILogger<EventRecorder> logger) : IEventRecorder
{
    private static readonly RecordResult NoPayload = new(RecordOutcome.NoPayload);
    private static readonly RecordResult NotStored = new(RecordOutcome.NotStored);

    public async Task<RecordResult> RecordAsync(RecordedEvent evt, RecordingContext context,
        CancellationToken ct = default)
    {
        var kind = evt.Kind;
        var payload = evt.Payload;
        var id = evt.Identity;
        var when = id.OccurredAt;

        switch (kind)
        {
            case ApiEventKind.AlarmChanged:
                return payload is ApiAlarmStatus alarm
                    ? await PersistAsync(async () => From(await deviceStore.AddAlarmHistoryAsync(alarm, id, ct), kind), kind,
                        ex => LogPersistAlarmHistoryFailed(ex, alarm.AlarmId), ct)
                    : NoPayload;

            case ApiEventKind.DetectorChanged:
                return payload is ApiDetectorStatus detector
                    ? await PersistAsync(async () => From(await deviceStore.AddDetectorHistoryAsync(detector, id, ct), kind),
                        kind, ex => LogPersistDetectorHistoryFailed(ex, detector.DetectorId), ct)
                    : NoPayload;

            // The two emergency kinds are handled separately on purpose: ApiEmergencyStopPayload does NOT derive
            // from ApiReasonPayload, so a shared `is ApiReasonPayload` test would silently drop every stop.
            case ApiEventKind.EmergencyStop:
                return payload is ApiEmergencyStopPayload stop
                    ? await PersistAsync(async () => FromEmergency(kind, await deviceStore.AddEmergencyStopAsync(
                        stop, when, id.EventIndex, evt.NotificationSentAt, ct)), kind,
                        ex => LogPersistEmergencyFailed(ex, kind), ct)
                    : NoPayload;

            case ApiEventKind.EmergencyResume:
                return payload is ApiEmergencyResumePayload resume
                    ? await PersistAsync(async () => FromEmergency(kind, await deviceStore.AddEmergencyResumeAsync(
                        resume, when, id.EventIndex, evt.NotificationSentAt, ct)), kind,
                        ex => LogPersistEmergencyFailed(ex, kind), ct)
                    : NoPayload;

            case ApiEventKind.SessionStarted:
                return payload is ApiSessionStartedPayload started
                    ? await ToAnimalAsync(context, kind, a => animalStore.ApplySessionStartedAsync(
                        a, started.SessionId, when, started.IsAnalysisDeferred, ct), ct)
                    : NoPayload;

            case ApiEventKind.SessionEnded:
                if (payload is not ApiSessionEndedPayload ended)
                    return NoPayload;

                return await WithAnimalAsync(context, kind, async a =>
                {
                    var (summary, conflict) = await animalStore.ApplySessionEndedAsync(a, ended.SessionId, when,
                        ended.CaptureTrialCount, ended.AnalysisTrialCount, ended.FailedTrialCount, ct);
                    return From(conflict, kind) with { SessionSummary = summary };
                }, ct);

            case ApiEventKind.BatchAnalysisStarted:
                return payload is ApiBatchAnalysisStartedPayload batchStarted
                    ? await ToAnimalAsync(context, kind, a => animalStore.ApplyBatchAnalysisStartedAsync(
                        a, batchStarted.SessionId, batchStarted.BatchId, when, batchStarted.AnalysisTrialCount, ct), ct)
                    : NoPayload;

            case ApiEventKind.BatchAnalysisEnded:
                return payload is ApiBatchAnalysisEndedPayload batchEnded
                    ? await ToAnimalAsync(context, kind, a => animalStore.ApplyBatchAnalysisEndedAsync(
                        a, batchEnded.SessionId, batchEnded.BatchId, when, batchEnded.AnalysisTrialCount,
                        batchEnded.FailedTrialCount, ct), ct)
                    : NoPayload;

            case ApiEventKind.TrialStarted:
            case ApiEventKind.TrialEnded:
            case ApiEventKind.TrialCaptureEnded:
            case ApiEventKind.TrialPelletPresented:
            case ApiEventKind.TrialAnimalSeen:
            case ApiEventKind.TrialRightHandSeen:
            case ApiEventKind.TrialPelletSeen:
            case ApiEventKind.IntertrialSegmentationBegin:
            case ApiEventKind.IntertrialSegmentationEnd:
            case ApiEventKind.IntertrialDetectionBegin:
            case ApiEventKind.IntertrialDetectionEnd:
            case ApiEventKind.IntertrialSegmentationError:
            case ApiEventKind.IntertrialSegmentationSaveError:
            case ApiEventKind.IntertrialDetectionError:
            case ApiEventKind.IntertrialDetectionSaveError:
            case ApiEventKind.IntertrialSegmentationSave:
            case ApiEventKind.IntertrialDetectionSave:
            case ApiEventKind.IntertrialPelletShift:
                return TrialValues(kind, payload, when, context) is { } trialValues
                    ? await ToAnimalAsync(context, kind, a => animalStore.ApplyTrialEventAsync(a, kind, trialValues, ct), ct)
                    : NoPayload;

            case ApiEventKind.IntertrialResponse:
                // ResponseData is the whole event: with it absent there is nothing to record. No Count > 0 guard:
                // empty lists must still replace the trial's existing result.
                return payload is ApiIntertrialResponsePayload response && response.ResponseData is { } data
                    ? await ToAnimalAsync(context, kind, a => animalStore.ReplaceIntertrialResultAsync(
                        a, response.SessionId, response.TrialId, response.BatchId, data, id, ct), ct)
                    : NoPayload;

            // Recorded even with a missing or malformed payload: the timestamp is the point of these events, and
            // FindTrials.py reads nothing else from them.
            case ApiEventKind.AutoClampEngaged:
            case ApiEventKind.AutoClampPreDisengage:
            case ApiEventKind.AutoClampDisengaged:
            case ApiEventKind.AutoClampPlayReleaseTone:
                {
                    var tone = payload as ApiReleaseTonePayload;
                    var values = new AutoClampEventValues(context.SessionId, id)
                    {
                        Attempt = context.CurrentAttempt,
                        SessionKnown = context.SessionKnown,
                        Intensity = (payload as ApiIntensityPayload)?.Intensity,
                        Frequency = tone?.Frequency,
                        Duration = tone?.Duration
                    };
                    return await ToAnimalAsync(context, kind,
                        a => animalStore.ApplyAutoClampEventAsync(a, kind, values, ct), ct);
                }

            // The status's own animal rather than the context's: the snapshot is the unambiguous source.
            case ApiEventKind.SystemStatus:
                {
                    if (payload is not ApiSystemStatus status)
                        return NoPayload;

                    if (status.Animal is not { } animal || string.IsNullOrWhiteSpace(animal.Identifier))
                        return new RecordResult(RecordOutcome.NoAnimal);

                    return await PersistAsync(async () => From(await animalStore.AddReachStatusIfChangedAsync(
                            animal.Identifier, animal.ReachStatusTotal, animal.ReachStatusDay,
                            DayPath.TryGetDay(status.Project.DayPath), id, ct), kind), kind,
                        ex => LogPersistReachStatusFailed(ex, animal.Identifier), ct);
                }

            // Each event is the new absolute Count for one column of the total or day reach-status table (the
            // Change field is ignored).
            case ApiEventKind.PelletPresentedCountChanged:
            case ApiEventKind.PelletConsumedCountChanged:
            case ApiEventKind.ReachCountChanged:
            case ApiEventKind.SuccessfulReachesCountChanged:
            case ApiEventKind.DayPelletPresentedCountChanged:
            case ApiEventKind.DayPelletConsumedCountChanged:
            case ApiEventKind.DayReachCountChanged:
            case ApiEventKind.DaySuccessfulReachesCountChanged:
                {
                    if (payload is not ApiCountChangePayload change)
                        return NoPayload;

                    var (scope, field) = ReachCountTarget(kind);
                    return await ToAnimalAsync(context, kind, a => animalStore.ApplyReachCountChangeAsync(
                        a, scope, field, change.Count, context.AttributionDay, id, ct), ct);
                }

            case ApiEventKind.AnimalSelected:
            case ApiEventKind.AnimalUpdated:
                {
                    if (payload is not ApiAnimalStatus status)
                        return NoPayload;

                    if (string.IsNullOrWhiteSpace(status.Identifier))
                        return new RecordResult(RecordOutcome.NoAnimal);

                    return await PersistAsync(async () => From(await animalStore.AddAnimalHistoryAsync(status, id, ct),
                        kind), kind, ex => LogPersistAnimalFailed(ex, status.Identifier), ct);
                }

            default:
                return NotStored;
        }
    }

    // Maps each *CountChanged event to the reach-status table (Total vs Day) and column it updates. The Day events
    // are the same four columns in the day table.
    public static (ReachCountScope Scope, ReachCountField Field) ReachCountTarget(ApiEventKind kind) => kind switch
    {
        ApiEventKind.PelletPresentedCountChanged => (ReachCountScope.Total, ReachCountField.PelletsPresented),
        ApiEventKind.PelletConsumedCountChanged => (ReachCountScope.Total, ReachCountField.PelletsConsumed),
        ApiEventKind.ReachCountChanged => (ReachCountScope.Total, ReachCountField.Reaches),
        ApiEventKind.SuccessfulReachesCountChanged => (ReachCountScope.Total, ReachCountField.SuccessfulReaches),
        ApiEventKind.DayPelletPresentedCountChanged => (ReachCountScope.Day, ReachCountField.PelletsPresented),
        ApiEventKind.DayPelletConsumedCountChanged => (ReachCountScope.Day, ReachCountField.PelletsConsumed),
        ApiEventKind.DayReachCountChanged => (ReachCountScope.Day, ReachCountField.Reaches),
        ApiEventKind.DaySuccessfulReachesCountChanged => (ReachCountScope.Day, ReachCountField.SuccessfulReaches),
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Not a reach-count-change event kind.")
    };

    private static TrialEventValues? TrialValues(ApiEventKind kind, object? payload, DateTime when,
        RecordingContext context) => kind switch
    {
        ApiEventKind.TrialStarted when payload is ApiTrialStartedPayload p =>
            new TrialEventValues(p.SessionId, p.TrialId, null, when)
            {
                Reason = p.Reason, AutoClampEnabled = context.TrialAutoClampEnabled
            },
        ApiEventKind.TrialEnded when payload is ApiTrialEndedPayload p =>
            new TrialEventValues(p.SessionId, p.TrialId, null, when) { Result = p.Result },
        ApiEventKind.TrialCaptureEnded when payload is ApiSessionTrialPayload p =>
            new TrialEventValues(p.SessionId, p.TrialId, null, when)
            {
                AutoClampEnabled = context.TrialAutoClampEnabled
            },
        ApiEventKind.TrialPelletPresented when payload is ApiSessionTrialPayload p =>
            new TrialEventValues(p.SessionId, p.TrialId, null, when),
        // BatchId is deliberately not read: it is deprecated and meaningless on these events (they fire during
        // capture, before any batch exists). Reading it would create a bogus BatchAnalysis row.
        ApiEventKind.TrialAnimalSeen or ApiEventKind.TrialRightHandSeen or ApiEventKind.TrialPelletSeen
            when payload is ApiTrialSeenPayload p =>
            new TrialEventValues(p.SessionId, p.TrialId, null, when),
        ApiEventKind.IntertrialSegmentationBegin or ApiEventKind.IntertrialSegmentationEnd
            or ApiEventKind.IntertrialDetectionBegin or ApiEventKind.IntertrialDetectionEnd
            when payload is ApiAnalysisTrialPayload p =>
            new TrialEventValues(p.SessionId, p.TrialId, p.BatchId, when),
        ApiEventKind.IntertrialSegmentationError or ApiEventKind.IntertrialSegmentationSaveError
            or ApiEventKind.IntertrialDetectionError or ApiEventKind.IntertrialDetectionSaveError
            when payload is ApiIntertrialErrorPayload p =>
            new TrialEventValues(p.SessionId, p.TrialId, p.BatchId, when) { Error = p.Error },
        ApiEventKind.IntertrialSegmentationSave or ApiEventKind.IntertrialDetectionSave
            when payload is ApiIntertrialSavePayload p =>
            new TrialEventValues(p.SessionId, p.TrialId, p.BatchId, when) { Location = p.Location },
        ApiEventKind.IntertrialPelletShift when payload is ApiPelletShiftPayload p =>
            new TrialEventValues(p.SessionId, p.TrialId, p.BatchId, when)
            {
                PelletShiftJson = JsonSerializer.Serialize(p, JsonDefaults.CamelCase)
            },
        _ => null
    };

    // Writes to the context's animal. With no animal selected the event is simply not stored: sessions can run with
    // no animal involved, so this is expected and is not an error condition.
    private Task<RecordResult> ToAnimalAsync(RecordingContext context, ApiEventKind kind,
        Func<string, Task<WriteResult>> write, CancellationToken ct) =>
        WithAnimalAsync(context, kind, async a => From(await write(a), kind), ct);

    private async Task<RecordResult> WithAnimalAsync(RecordingContext context, ApiEventKind kind,
        Func<string, Task<RecordResult>> write, CancellationToken ct)
    {
        var identifier = context.AnimalIdentifier;

        if (string.IsNullOrWhiteSpace(identifier))
        {
            LogNoAnimalSelected(kind);
            return new RecordResult(RecordOutcome.NoAnimal);
        }

        return await PersistAsync(() => write(identifier), kind,
            ex => LogPersistEventFailed(ex, kind, identifier), ct);
    }

    private static async Task<RecordResult> PersistAsync(Func<Task<RecordResult>> write, ApiEventKind kind,
        Action<Exception> logFailure, CancellationToken ct)
    {
        try
        {
            return await write();
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logFailure(ex);
            return new RecordResult(RecordOutcome.Failed);
        }
    }

    // Moq's loose mocks return a completed Task whose result is null, so a null result is no conflict.
    private RecordResult From(WriteResult? result, ApiEventKind kind) => From(result?.Conflict, kind);

    private RecordResult From(string? conflict, ApiEventKind kind)
    {
        if (conflict is null)
            return new RecordResult(RecordOutcome.Recorded);

        LogContentConflict(kind, conflict);
        return new RecordResult(RecordOutcome.Conflict) { Conflict = conflict };
    }

    private RecordResult FromEmergency(ApiEventKind kind, (int? Id, string? Conflict) result) =>
        From(result.Conflict, kind) with { EmergencyRowId = result.Id };

    // Not a warning: an event arriving with no animal selected is normal and is simply not stored.
    [LoggerMessage(Level = LogLevel.Debug, Message = "{kind} received with no animal selected; not stored.")]
    private partial void LogNoAnimalSelected(ApiEventKind kind);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "{kind}: event content differs from the stored copy; check the file and RPC serialization. {conflict}")]
    private partial void LogContentConflict(ApiEventKind kind, string conflict);

    [LoggerMessage(Level = LogLevel.Error, Message = "Failed to persist {kind} for {identifier}")]
    private partial void LogPersistEventFailed(Exception ex, ApiEventKind kind, string identifier);

    [LoggerMessage(Level = LogLevel.Error, Message = "Failed to persist reach status for {identifier}")]
    private partial void LogPersistReachStatusFailed(Exception ex, string identifier);

    [LoggerMessage(Level = LogLevel.Error, Message = "Failed to persist animal info for {identifier}")]
    private partial void LogPersistAnimalFailed(Exception ex, string identifier);

    [LoggerMessage(Level = LogLevel.Error, Message = "Failed to persist alarm history for {alarmId}")]
    private partial void LogPersistAlarmHistoryFailed(Exception ex, ApiAlarmKind alarmId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Failed to persist detector history for {detectorId}")]
    private partial void LogPersistDetectorHistoryFailed(Exception ex, ApiDetectorKind detectorId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Failed to persist emergency history for {kind}")]
    private partial void LogPersistEmergencyFailed(Exception ex, ApiEventKind kind);
}
