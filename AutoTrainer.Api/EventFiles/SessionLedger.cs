using AutoTrainer.Api.ApiTypes;
using AutoTrainer.Api.Recording;

namespace AutoTrainer.Api.EventFiles;

// Decides, before anything is written, which sessions a load records: those whose sessionStarted is in the target
// day's files and whose close is found, in the target day or, for a session open at midnight, in the next day's
// files. A session closes once it has ended -- by its own sessionEnded, or by the next sessionStarted, since the
// device runs one session at a time and some sessions never send sessionEnded -- and every batch analysis it
// started has ended. A load therefore never records a partial session.
internal sealed class SessionLedger
{
    private readonly HashSet<string> _started = new(StringComparer.Ordinal);
    private readonly HashSet<string> _ended = new(StringComparer.Ordinal);
    private readonly HashSet<(string Session, string Batch)> _openBatches = [];
    private readonly HashSet<string> _open = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string File, int Line)> _nextDayClose = new(StringComparer.Ordinal);
    private string? _current;
    private bool _targetDayEnded;

    // Started in the target day and not closed by its end. Fixed by EndTargetDay; shrinks as the next day closes them.
    public IReadOnlySet<string> OpenSessions => _open;

    // The sessions to record.
    public IReadOnlySet<string> Loaded => _started.Where(s => !_open.Contains(s)).ToHashSet(StringComparer.Ordinal);

    // Still open after the next day's files ran out (or with no next day at all).
    public IReadOnlyList<string> Unclosed => [.. _open.Order(StringComparer.Ordinal)];

    // Where each session finished from the next day closed.
    public IReadOnlyDictionary<string, (string File, int Line)> NextDayClose => _nextDayClose;

    // A target-day row of one of the four session-lifecycle kinds.
    public void Observe(ApiEventKind kind, object payload, string file, int line)
    {
        if (kind == ApiEventKind.SessionStarted && payload is ApiSessionStartedPayload started
            && !string.IsNullOrWhiteSpace(started.SessionId))
            _started.Add(started.SessionId);

        Apply(kind, payload);
    }

    public void EndTargetDay()
    {
        _targetDayEnded = true;
        foreach (var session in _started.Where(s => !IsClosed(s)))
            _open.Add(session);
    }

    // A next-day row of one of the four session-lifecycle kinds. Only the sessions still open are tracked; the rest
    // of the next day belongs to that day's own load.
    public void ObserveNextDay(ApiEventKind kind, object payload, string file, int line)
    {
        if (!_targetDayEnded)
            throw new InvalidOperationException("EndTargetDay must be called before the next day is observed.");

        Apply(kind, payload);

        foreach (var session in _open.Where(IsClosed).ToList())
        {
            _open.Remove(session);
            _nextDayClose[session] = (file, line);
        }
    }

    // Whether the loader records this row. Session-parented kinds take their session from the payload; auto-clamp
    // kinds take the context's session while one is in progress. A target-day row of any other kind is always
    // recorded; nothing unparented is recorded from the next day, and a peeked session's next-day rows only up to
    // and including the row that closed it.
    public bool ShouldRecord(ApiEventKind kind, object? payload, RecordingContext context, bool nextDay, string file,
        int line)
    {
        string? session;
        if (IsSessionParented(kind))
            session = SessionOf(payload);
        else if (IsAutoClamp(kind) && context.SessionId is not null)
            session = context.SessionId;
        else
            return !nextDay;

        if (session is null || !_started.Contains(session) || _open.Contains(session))
            return false;

        if (!nextDay)
            return true;

        return _nextDayClose.TryGetValue(session, out var close) && IsAtOrBefore(file, line, close);
    }

    // Hour files sort by name within a device directory, so an ordinal comparison orders them by hour.
    public static bool IsAtOrBefore(string file, int line, (string File, int Line) position)
    {
        var order = string.CompareOrdinal(file, position.File);
        return order < 0 || (order == 0 && line <= position.Line);
    }

    public static bool IsSessionParented(ApiEventKind kind) => kind is ApiEventKind.SessionStarted
        or ApiEventKind.SessionEnded or ApiEventKind.BatchAnalysisStarted or ApiEventKind.BatchAnalysisEnded
        or ApiEventKind.TrialStarted or ApiEventKind.TrialEnded or ApiEventKind.TrialCaptureEnded
        or ApiEventKind.TrialPelletPresented or ApiEventKind.TrialAnimalSeen or ApiEventKind.TrialRightHandSeen
        or ApiEventKind.TrialPelletSeen or ApiEventKind.IntertrialSegmentationBegin
        or ApiEventKind.IntertrialSegmentationEnd or ApiEventKind.IntertrialSegmentationError
        or ApiEventKind.IntertrialSegmentationSave or ApiEventKind.IntertrialSegmentationSaveError
        or ApiEventKind.IntertrialDetectionBegin or ApiEventKind.IntertrialDetectionEnd
        or ApiEventKind.IntertrialDetectionError or ApiEventKind.IntertrialDetectionSave
        or ApiEventKind.IntertrialDetectionSaveError or ApiEventKind.IntertrialPelletShift
        or ApiEventKind.IntertrialResponse;

    public static bool IsLifecycle(ApiEventKind kind) => kind is ApiEventKind.SessionStarted
        or ApiEventKind.SessionEnded or ApiEventKind.BatchAnalysisStarted or ApiEventKind.BatchAnalysisEnded;

    private static bool IsAutoClamp(ApiEventKind kind) => kind is ApiEventKind.AutoClampEngaged
        or ApiEventKind.AutoClampPlayReleaseTone or ApiEventKind.AutoClampPreDisengage
        or ApiEventKind.AutoClampDisengaged;

    private static string? SessionOf(object? payload)
    {
        var value = payload switch
        {
            ApiSessionStartedPayload p => p.SessionId,
            ApiSessionEndedPayload p => p.SessionId,
            ApiBatchAnalysisStartedPayload p => p.SessionId,
            ApiBatchAnalysisEndedPayload p => p.SessionId,
            ApiTrialStartedPayload p => p.SessionId,
            ApiTrialEndedPayload p => p.SessionId,
            ApiSessionTrialPayload p => p.SessionId,
            ApiTrialSeenPayload p => p.SessionId,
            ApiAnalysisTrialPayload p => p.SessionId,
            ApiIntertrialErrorPayload p => p.SessionId,
            ApiIntertrialSavePayload p => p.SessionId,
            ApiPelletShiftPayload p => p.SessionId,
            ApiIntertrialResponsePayload p => p.SessionId,
            _ => null
        };
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private void Apply(ApiEventKind kind, object payload)
    {
        switch (payload)
        {
            case ApiSessionStartedPayload started when kind == ApiEventKind.SessionStarted:
                if (_current is { } previous && previous != started.SessionId)
                    _ended.Add(previous);
                _current = string.IsNullOrWhiteSpace(started.SessionId) ? null : started.SessionId;
                break;

            case ApiSessionEndedPayload ended when kind == ApiEventKind.SessionEnded:
                _ended.Add(ended.SessionId);
                if (_current == ended.SessionId)
                    _current = null;
                break;

            case ApiBatchAnalysisStartedPayload batch when kind == ApiEventKind.BatchAnalysisStarted:
                _openBatches.Add((batch.SessionId, batch.BatchId));
                break;

            case ApiBatchAnalysisEndedPayload batch when kind == ApiEventKind.BatchAnalysisEnded:
                _openBatches.Remove((batch.SessionId, batch.BatchId));
                break;
        }
    }

    private bool IsClosed(string session) =>
        _ended.Contains(session) && !_openBatches.Any(b => b.Session == session);
}
