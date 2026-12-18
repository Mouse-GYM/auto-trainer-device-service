using AutoTrainer.Api.ApiTypes;
using AutoTrainer.Api.Data;

namespace AutoTrainer.Api.Recording;

// The recording state the live device and the event-file loader both track: the selected animal, the in-progress
// session for auto-clamp events (which carry no session_id), the day attribution for day*CountChanged events
// (which carry no day), the open auto-clamp attempts, and whether autoclamp has been enabled during the current trial
// (the setting's events name no trial). The device calls each operation exactly where it commits the same model
// state; the loader drives it through Advance. Not thread-safe: each owner drives it from one sequence of events.
public sealed class RecordingContextTracker(TimeZoneInfo zone)
{
    // While false, a status snapshot's project.session_id seeds the session. Session events set it; a resync clears
    // it. Snapshots are otherwise ignored because project.session_id keeps an ended session's id, and a GetStatus
    // snapshot can be older than a SessionStarted already applied.
    private bool _lifecycleSeen;

    // One open attempt per (animal, session), mirroring the store's lookup, which only looks in the selected
    // animal's database and within the current session. Switching animal or session hides an entry without
    // removing it, so A -> B -> A restores A's open attempt.
    private readonly Dictionary<(string? Animal, string? Session), EventIdentity> _openAttempts = [];

    // The setting as last reported by an event. Null until one reports it, and again whenever it may have changed
    // unseen (see ForgetAutoClampEnabled).
    private bool? _autoClampEnabled;

    private (string Session, int Trial)? _currentTrial;

    // True once autoclamp is seen enabled during the current trial, false while it has been off throughout, null when
    // that is not known.
    public bool? TrialAutoClampEnabled { get; private set; }

    public string? AnimalIdentifier { get; private set; }

    public string? CurrentSessionId { get; private set; }

    public DateOnly? LastDayPathDay { get; private set; }

    public DateOnly? LastDayStartedDay { get; private set; }

    // The newer of the most recent systemStatus DayPath day and DayStarted day, null until either is seen. A new
    // day's counts are then recorded against the new day even before the next systemStatus arrives.
    public DateOnly? CurrentDeviceDay =>
        LastDayPathDay is { } p
            ? (LastDayStartedDay is { } s && s > p ? s : p)
            : LastDayStartedDay;

    public EventIdentity? CurrentAttempt =>
        _openAttempts.TryGetValue((AnimalIdentifier, CurrentSessionId), out var a) ? a : null;

    public void ObserveDayPath(DateOnly? day)
    {
        if (day is not null)
            LastDayPathDay = day;
    }

    public void SeedSession(string? sessionId)
    {
        if (!_lifecycleSeen && !string.IsNullOrWhiteSpace(sessionId))
            CurrentSessionId = sessionId;
    }

    public void SetAnimal(string? identifier) => AnimalIdentifier = Blank(identifier);

    public void SessionStarted(string sessionId)
    {
        _lifecycleSeen = true;
        CurrentSessionId = Blank(sessionId);
    }

    public void SessionEnded(string sessionId)
    {
        _lifecycleSeen = true;

        foreach (var key in _openAttempts.Keys.Where(k => k.Session == sessionId).ToList())
            _openAttempts.Remove(key);

        if (sessionId == CurrentSessionId)
            CurrentSessionId = null;
    }

    // DayStarted.Date is epoch seconds for the producer's local midnight. Read in the producer's zone, its calendar
    // date matches the DayPath date, which the UTC date can miss by a day.
    public void DayStarted(double epochSeconds) =>
        LastDayStartedDay = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(
            DateTimeOffset.FromUnixTimeMilliseconds((long)Math.Round(epochSeconds * 1000)).UtcDateTime, zone));

    public void ResetSessionLifecycle() => _lifecycleSeen = false;

    public void AutoClampEngaged(EventIdentity identity) =>
        _openAttempts[(AnimalIdentifier, CurrentSessionId)] = identity;

    public void AutoClampDisengaged() => _openAttempts.Remove((AnimalIdentifier, CurrentSessionId));

    // Only from events, never from a command response: the event files do not contain those, and a load must derive
    // the same state.
    public void ObserveAutoClampEnabled(bool enabled)
    {
        _autoClampEnabled = enabled;
        if (enabled)
            TrialAutoClampEnabled = true;
    }

    // The setting may have changed with no event to say so: after a connection gap, or when the producer restarts,
    // which puts the setting back to its configured value. A trial already seen enabled stays enabled.
    public void ForgetAutoClampEnabled()
    {
        _autoClampEnabled = null;
        if (TrialAutoClampEnabled == false)
            TrialAutoClampEnabled = null;
    }

    public void TrialStarted(string sessionId, int trialId)
    {
        _currentTrial = (sessionId, trialId);
        TrialAutoClampEnabled = _autoClampEnabled;
    }

    // For a trial whose start was missed only the setting it ended with is known. On is enough to say it was enabled;
    // off is not enough to say it was off throughout.
    public void TrialCaptureEnded(string sessionId, int trialId)
    {
        if (_currentTrial == (sessionId, trialId))
            return;

        _currentTrial = (sessionId, trialId);
        TrialAutoClampEnabled = _autoClampEnabled == true ? true : null;
    }

    public RecordingContext Snapshot() =>
        new(AnimalIdentifier, CurrentSessionId, _lifecycleSeen || CurrentSessionId is not null, CurrentDeviceDay,
            CurrentAttempt, TrialAutoClampEnabled);

    // Loads only: applies the same operations, in the same order and with the same guards, as the device's handling
    // of the event, then snapshots. After an autoClampDisengaged the open attempt is removed once the snapshot (which
    // still carries it) is taken, as the device does after recording. The live-versus-file equivalence tests pin the
    // two dispatches together.
    public RecordingContext Advance(ApiEventKind kind, object? payload, EventIdentity identity)
    {
        switch (kind)
        {
            case ApiEventKind.SystemStatus when payload is ApiSystemStatus s:
                ObserveDayPath(DayPath.TryGetDay(s.Project.DayPath));
                SeedSession(s.Project.SessionId);
                SetAnimal(s.Animal?.Identifier);
                ObserveAutoClampEnabled(s.Behavior.IsAutoClampEnabled);
                break;

            case ApiEventKind.AutoClampEnabledChanged when payload is ApiIsEnabledPayload p:
                ObserveAutoClampEnabled(p.IsEnabled);
                break;

            case ApiEventKind.ApplicationLaunched or ApiEventKind.ApplicationTerminating:
                ForgetAutoClampEnabled();
                break;

            case ApiEventKind.TrialStarted when payload is ApiTrialStartedPayload p:
                TrialStarted(p.SessionId, p.TrialId);
                break;

            case ApiEventKind.TrialCaptureEnded when payload is ApiSessionTrialPayload p:
                TrialCaptureEnded(p.SessionId, p.TrialId);
                break;

            case ApiEventKind.SessionStarted when payload is ApiSessionStartedPayload p:
                SessionStarted(p.SessionId);
                break;

            case ApiEventKind.SessionEnded when payload is ApiSessionEndedPayload p:
                SessionEnded(p.SessionId);
                break;

            case ApiEventKind.DayStarted when payload is ApiDayStartedPayload d:
                DayStarted(d.Date);
                break;

            // AnimalUpdated for another animal switches the selection, as the device's OnAnimalChanged does.
            case ApiEventKind.AnimalSelected or ApiEventKind.AnimalUpdated
                when payload is ApiAnimalStatus a && !string.IsNullOrWhiteSpace(a.Identifier):
                SetAnimal(a.Identifier);
                break;

            case ApiEventKind.AnimalSelected when payload is null:
                SetAnimal(null);
                break;

            case ApiEventKind.AutoClampEngaged:
                AutoClampEngaged(identity);
                break;
        }

        var snapshot = Snapshot();

        if (kind == ApiEventKind.AutoClampDisengaged)
            AutoClampDisengaged();

        return snapshot;
    }

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}
