using AutoTrainer.Api.ApiTypes;
using AutoTrainer.Api.Data;
using AutoTrainer.Api.Data.Entities;
using AutoTrainer.Api.Data.Stores;
using AutoTrainer.Api.Models;
using AutoTrainer.Api.Recording;

namespace AutoTrainer.Api.EventFiles;

public interface IEventFileLoader
{
    Task<EventLoadResult> LoadAsync(EventLoadRequest request, CancellationToken ct = default);
}

// Loads one completed device-local day of the producer's hourly event files through the same recorder the live
// path uses, so the database ends as if every event had arrived over RPC. It never touches the live model or
// SignalR: the only thing it reads from the device is its configuration. Every load runs in this process, one at
// a time, and every call saves exactly one EventLoadRun row.
public sealed partial class EventFileLoader(AutotrainerDevice device, IDeviceDataStore deviceStore,
    IEventRecorder recorder, TimeProvider time, ILogger<EventFileLoader> logger) : IEventFileLoader
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<EventLoadResult> LoadAsync(EventLoadRequest request, CancellationToken ct = default)
    {
        var startedAt = time.GetUtcNow().UtcDateTime;
        var acquired = false;

        try
        {
            // The running service records the current day itself, and its files are still being written. The
            // refusal lives here so it holds for the job, the endpoint and the command alike.
            if (request.Day >= DateOnly.FromDateTime(time.GetLocalNow().DateTime))
                throw new EventLoadException(
                    $"{request.Day:yyyy-MM-dd} is the current or a future device day; the running service records it.");

            await _gate.WaitAsync(ct);
            acquired = true;

            var result = await RunAsync(request.Day, ct);
            LogLoadSummary(request.Day, result.FilesRead.Count, result.Kinds.Values.Sum(k => k.Recorded),
                result.Kinds.Values.Sum(k => k.Skipped), result.Kinds.Values.Sum(k => k.Failed),
                result.Conflicts.Count, result.Problems.Count, result.UnclosedSessions.Count);

            await SaveRunAsync(request, startedAt, "completed", null, result);
            return result;
        }
        catch (EventLoadException ex)
        {
            await SaveRunAsync(request, startedAt, "refused", ex.Message, null);
            throw;
        }
        catch (OperationCanceledException ex)
        {
            await SaveRunAsync(request, startedAt, "canceled", ex.Message, null);
            throw;
        }
        catch (Exception ex)
        {
            await SaveRunAsync(request, startedAt, "failed", ex.Message, null);
            throw;
        }
        finally
        {
            if (acquired)
                _gate.Release();
        }
    }

    private async Task<EventLoadResult> RunAsync(DateOnly day, CancellationToken ct)
    {
        var (deviceId, root) = await ResolveConfigurationAsync(ct);
        var zone = time.LocalTimeZone;

        var deviceDirectory = EventFileLocator.FindDeviceDirectory(root, day, deviceId);
        var hourFiles = EventFileLocator.FindHourFiles(deviceDirectory, day, deviceId);
        var missingHours = Enumerable.Range(0, 24).Where(h => !hourFiles.ContainsKey(h)).ToList();
        var targetFiles = hourFiles.Values.ToList();

        var run = new LoadRun();

        // Pre-pass: settle which sessions to record before anything is written.
        var ledger = new SessionLedger();
        var preClock = new ProducerClock(zone);
        var verified = false;

        foreach (var file in targetFiles)
            PrePassFile(file, nextDay: false, ledger, preClock, zone, ref verified, kept: null, ct);

        ledger.EndTargetDay();

        var nextDayFiles = new List<string>();
        var kept = new List<EventLoadProblem>();
        if (ledger.OpenSessions.Count > 0
            && EventFileLocator.TryFindDeviceDirectory(root, day.AddDays(1), deviceId, out var nextDirectory))
        {
            foreach (var file in EventFileLocator.FindHourFiles(nextDirectory!, day.AddDays(1), deviceId).Values)
            {
                if (ledger.OpenSessions.Count == 0)
                    break;
                PrePassFile(file, nextDay: true, ledger, preClock, zone, ref verified, kept, ct);
            }
        }

        // The processing pass reads, and reports, the next day only up to the last close; a problem after it, or
        // every problem when no close was found, is reported from here, so each appears exactly once.
        (string File, int Line)? lastClose = ledger.NextDayClose.Count == 0
            ? null
            : ledger.NextDayClose.Values.MaxBy(c => c, PositionComparer.Instance);

        foreach (var problem in kept)
            if (lastClose is not { } close || !SessionLedger.IsAtOrBefore(problem.File, problem.Line, close))
                run.Problems.Add(problem);

        // Processing pass.
        var tracker = new RecordingContextTracker(zone);
        var clock = new ProducerClock(zone);

        foreach (var file in targetFiles)
            await ProcessFileAsync(file, nextDay: false, limit: null, ledger, tracker, clock, run, ct);

        if (lastClose is { } last && EventFileLocator.TryFindDeviceDirectory(root, day.AddDays(1), deviceId,
                out var nextDirectoryForProcessing))
        {
            foreach (var file in EventFileLocator.FindHourFiles(nextDirectoryForProcessing!, day.AddDays(1), deviceId)
                         .Values.Where(f => string.CompareOrdinal(f, last.File) <= 0))
            {
                nextDayFiles.Add(file);
                await ProcessFileAsync(file, nextDay: true, limit: last, ledger, tracker, clock, run, ct);
            }
        }

        return new EventLoadResult(day, deviceId, deviceDirectory, [.. targetFiles, .. nextDayFiles], missingHours,
            run.Kinds, run.UnreadableRows, run.Problems, run.Conflicts, ledger.Unclosed, verified);
    }

    private async Task<(string DeviceId, string Root)> ResolveConfigurationAsync(CancellationToken ct)
    {
        var live = device.Configuration;
        if (!string.IsNullOrWhiteSpace(live.DeviceId) && !string.IsNullOrWhiteSpace(live.DataLocation))
            return (live.DeviceId, live.DataLocation);

        var stored = await deviceStore.GetLatestSystemConfigurationAsync(ct);
        if (stored is not null && !string.IsNullOrWhiteSpace(stored.DeviceId)
            && !string.IsNullOrWhiteSpace(stored.DataLocation))
            return (stored.DeviceId, stored.DataLocation);

        throw new EventLoadException(
            "No device configuration: none has arrived from the producer since the service started, and none is stored.");
    }

    // Reads only dayStarted (the zone check) and the four session-lifecycle kinds. A row is accepted by the same
    // rule the processing pass applies, so a row that pass will skip never decides a session's start or close.
    // Target-day failures are passed over here and reported by the processing pass; next-day failures are kept,
    // since the processing pass reads the next day only up to the last close.
    private void PrePassFile(string file, bool nextDay, SessionLedger ledger, ProducerClock clock, TimeZoneInfo zone,
        ref bool verified, List<EventLoadProblem>? kept, CancellationToken ct)
    {
        try
        {
            using var reader = new StreamReader(file);
            EventFileColumns? columns = null;

            foreach (var record in EventCsvReader.Read(reader))
            {
                ct.ThrowIfCancellationRequested();

                if (columns is null)
                {
                    if (!EventFileColumns.TryCreate(record, out columns, out var headerProblem))
                    {
                        kept?.Add(new EventLoadProblem(EventLoadProblemKind.FileUnreadable, file, record.Line, null,
                            headerProblem!));
                        return;
                    }

                    continue;
                }

                if (!columns.TryGet(record, columns.EventName, "EventName", out var eventName, out _)
                    || !EventFileRow.TryResolveKind(eventName!, out var kind))
                {
                    kept?.Add(new EventLoadProblem(EventLoadProblemKind.UnknownKind, file, record.Line, null,
                        $"unknown event kind '{eventName}'"));
                    continue;
                }

                if (kind != ApiEventKind.DayStarted && !SessionLedger.IsLifecycle(kind))
                    continue;

                var accepted = TryAcceptRow(record, columns, clock, out _, out _, out var payload, out var problem);
                if (!accepted)
                {
                    if (SessionLedger.IsLifecycle(kind))
                        kept?.Add(problem! with { File = file });
                    continue;
                }

                if (kind == ApiEventKind.DayStarted)
                {
                    if (payload is ApiDayStartedPayload started)
                    {
                        CheckZone(started, zone, file, record.Line);
                        verified = true;
                    }

                    continue;
                }

                if (payload is null)
                    continue;

                if (nextDay)
                {
                    ledger.ObserveNextDay(kind, payload, file, record.Line);
                    if (ledger.OpenSessions.Count == 0)
                        return;
                }
                else
                {
                    ledger.Observe(kind, payload, file, record.Line);
                }
            }
        }
        catch (EventCsvException ex)
        {
            kept?.Add(new EventLoadProblem(EventLoadProblemKind.FileUnreadable, file, ex.Line, null, ex.Message));
        }
        catch (IOException ex)
        {
            kept?.Add(new EventLoadProblem(EventLoadProblemKind.FileUnreadable, file, 0, null, ex.Message));
        }
    }

    // dayStarted's date is the producer's local midnight. If it is not midnight in this service's zone, every
    // converted time and day attribution would be wrong, so nothing is loaded.
    private static void CheckZone(ApiDayStartedPayload started, TimeZoneInfo zone, string file, int line)
    {
        var local = TimeZoneInfo.ConvertTimeFromUtc(EventTime.FromEpoch(started.Date), zone);
        if (local.TimeOfDay != TimeSpan.Zero)
            throw new EventLoadException(
                $"{file}:{line}: dayStarted is {local:yyyy-MM-dd HH:mm:ss} in {zone.Id}, not midnight. The service's " +
                "local time zone does not match the producer's; nothing was loaded.");
    }

    private async Task ProcessFileAsync(string file, bool nextDay, (string File, int Line)? limit,
        SessionLedger ledger, RecordingContextTracker tracker, ProducerClock clock, LoadRun run, CancellationToken ct)
    {
        IEnumerator<EventCsvRecord> records;
        StreamReader reader;

        try
        {
            reader = new StreamReader(file);
            records = EventCsvReader.Read(reader).GetEnumerator();
        }
        catch (IOException ex)
        {
            run.Problems.Add(new EventLoadProblem(EventLoadProblemKind.FileUnreadable, file, 0, null, ex.Message));
            return;
        }

        using (reader)
        using (records)
        {
            EventFileColumns? columns = null;

            while (true)
            {
                try
                {
                    if (!records.MoveNext())
                        return;
                }
                catch (EventCsvException ex)
                {
                    run.Problems.Add(new EventLoadProblem(EventLoadProblemKind.FileUnreadable, file, ex.Line, null,
                        ex.Message));
                    return;
                }
                catch (IOException ex)
                {
                    run.Problems.Add(new EventLoadProblem(EventLoadProblemKind.FileUnreadable, file, 0, null,
                        ex.Message));
                    return;
                }

                var record = records.Current;

                if (limit is { } stop && !SessionLedger.IsAtOrBefore(file, record.Line, stop))
                    return;

                if (columns is null)
                {
                    if (!EventFileColumns.TryCreate(record, out columns, out var headerProblem))
                    {
                        run.Problems.Add(new EventLoadProblem(EventLoadProblemKind.FileUnreadable, file, record.Line,
                            null, headerProblem!));
                        return;
                    }

                    continue;
                }

                await ProcessRowAsync(file, record, columns, nextDay, ledger, tracker, clock, run, ct);
                ct.ThrowIfCancellationRequested();
            }
        }
    }

    private async Task ProcessRowAsync(string file, EventCsvRecord record, EventFileColumns columns, bool nextDay,
        SessionLedger ledger, RecordingContextTracker tracker, ProducerClock clock, LoadRun run, CancellationToken ct)
    {
        if (!TryAcceptRow(record, columns, clock, out var row, out var identity, out var payload, out var problem))
        {
            run.Problems.Add(problem! with { File = file });
            run.UnreadableRows++;
            if (problem!.EventKind is { } skippedKind)
                run.Count(skippedKind, skipped: 1);
            return;
        }

        if (!row!.EventIdMatches)
            run.Problems.Add(new EventLoadProblem(EventLoadProblemKind.EventIdMismatch, file, record.Line, row.Kind,
                $"EventId does not match {row.Kind}; the row is processed by its EventName"));

        var context = tracker.Advance(row.Kind, payload, identity);

        if (!ledger.ShouldRecord(row.Kind, payload, context, nextDay, file, record.Line))
        {
            run.Count(row.Kind, skipped: 1);
            return;
        }

        var result = await recorder.RecordAsync(new RecordedEvent(row.Kind, payload, identity), context, ct);

        switch (result.Outcome)
        {
            case RecordOutcome.Recorded:
                run.Count(row.Kind, recorded: 1);
                break;
            case RecordOutcome.Failed:
                run.Count(row.Kind, failed: 1);
                break;
            case RecordOutcome.Conflict:
                run.Count(row.Kind, conflicts: 1);
                run.Conflicts.Add(new EventConflict(file, record.Line, row.Kind, identity,
                    AnimalOf(payload, context) ?? "", result.Conflict ?? ""));
                break;
            default:
                run.Count(row.Kind, skipped: 1);
                break;
        }
    }

    // The one acceptance rule both passes share: the row parses, its local time converts (not in the repeated DST
    // hour or the spring-forward gap), and its payload deserializes to the kind's payload type. A parsed None is
    // success with a null payload, which keeps its live meaning. The problem's File is filled in by the caller.
    private static bool TryAcceptRow(EventCsvRecord record, EventFileColumns columns, ProducerClock clock,
        out EventFileRow? row, out EventIdentity identity, out object? payload, out EventLoadProblem? problem)
    {
        identity = default;
        payload = null;
        problem = null;

        if (!EventFileRow.TryParse(record, columns, out row, out var kind, out var parseProblem))
        {
            problem = new EventLoadProblem(
                kind is null ? EventLoadProblemKind.UnknownKind : EventLoadProblemKind.UnreadableRow, "", record.Line,
                kind, parseProblem!);
            return false;
        }

        if (!clock.TryToUtc(row!.LocalTime, out var utc, out var timeProblem, out var ambiguous))
        {
            problem = new EventLoadProblem(
                ambiguous ? EventLoadProblemKind.AmbiguousTime : EventLoadProblemKind.InvalidTime, "", record.Line,
                row.Kind, timeProblem!);
            return false;
        }

        identity = new EventIdentity(EventTime.RoundToMilliseconds(utc), row.Index);

        if (!TryReadPayload(row, out payload, out var payloadProblem))
        {
            problem = new EventLoadProblem(EventLoadProblemKind.UnreadablePayload, "", record.Line, row.Kind,
                payloadProblem!);
            return false;
        }

        return true;
    }

    // A kind with no payload type carries nothing the service reads, so its Data is not converted.
    private static bool TryReadPayload(EventFileRow row, out object? payload, out string? problem)
    {
        payload = null;
        problem = null;

        if (ApiEventPayloadMap.PayloadType(row.Kind) is null)
            return true;

        JsonElement? json;
        try
        {
            json = PythonLiteral.ToJson(row.Data);
        }
        catch (PythonLiteralException ex)
        {
            problem = $"Data does not parse: {ex.Message}";
            return false;
        }

        payload = EventPayloads.Deserialize(row.Kind, json, out var failure);
        if (failure is not null)
        {
            problem = $"Data does not deserialize as {failure.PayloadType.Name}: {failure.Exception.Message}";
            return false;
        }

        return true;
    }

    private static string? AnimalOf(object? payload, RecordingContext context) => payload switch
    {
        ApiSystemStatus status => status.Animal?.Identifier,
        ApiAnimalStatus status => status.Identifier,
        _ => context.AnimalIdentifier
    };

    private async Task SaveRunAsync(EventLoadRequest request, DateTime startedAt, string outcome, string? message,
        EventLoadResult? result)
    {
        var run = new EventLoadRun
        {
            StartedAt = startedAt,
            EndedAt = time.GetUtcNow().UtcDateTime,
            Caller = request.Caller,
            Day = request.Day,
            Outcome = outcome,
            Message = message,
            Recorded = result?.Kinds.Values.Sum(k => k.Recorded) ?? 0,
            Skipped = result?.Kinds.Values.Sum(k => k.Skipped) ?? 0,
            Failed = result?.Kinds.Values.Sum(k => k.Failed) ?? 0,
            Conflicts = result?.Conflicts.Count ?? 0,
            Problems = result?.Problems.Count ?? 0,
            ResultJson = result is null ? null : JsonSerializer.Serialize(result, JsonDefaults.CamelCase)
        };

        // Best effort: a failure to save never replaces what the load returns or throws.
        try
        {
            await deviceStore.AddEventLoadRunAsync(run, CancellationToken.None);
        }
        catch (Exception ex)
        {
            LogSaveRunFailed(ex, request.Day);
        }
    }

    private sealed class LoadRun
    {
        public Dictionary<ApiEventKind, EventKindCounts> Kinds { get; } = [];
        public List<EventLoadProblem> Problems { get; } = [];
        public List<EventConflict> Conflicts { get; } = [];
        public int UnreadableRows { get; set; }

        public void Count(ApiEventKind kind, int recorded = 0, int skipped = 0, int failed = 0, int conflicts = 0)
        {
            var c = Kinds.GetValueOrDefault(kind);
            Kinds[kind] = new EventKindCounts(c.Recorded + recorded, c.Skipped + skipped, c.Failed + failed,
                c.Conflicts + conflicts);
        }
    }

    private sealed class PositionComparer : IComparer<(string File, int Line)>
    {
        public static readonly PositionComparer Instance = new();

        public int Compare((string File, int Line) x, (string File, int Line) y)
        {
            var order = string.CompareOrdinal(x.File, y.File);
            return order != 0 ? order : x.Line.CompareTo(y.Line);
        }
    }

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Loaded {day}: {files} files, {recorded} recorded, {skipped} skipped, {failed} failed, {conflicts} conflicts, {problems} problems, {unclosed} unclosed sessions.")]
    private partial void LogLoadSummary(DateOnly day, int files, int recorded, int skipped, int failed, int conflicts,
        int problems, int unclosed);

    [LoggerMessage(Level = LogLevel.Error, Message = "Failed to save the event-load run for {day}.")]
    private partial void LogSaveRunFailed(Exception ex, DateOnly day);
}
