using System.Globalization;
using System.Text;
using AutoTrainer.Api.ApiTypes;

namespace AutoTrainer.Api.Tests.EventFiles;

// One event as the producer writes it. Data is the Python repr; Payload, when set, is the same context as the C#
// payload object, for building the wire copy. Local is the producer's naive local wall clock.
internal sealed record FixtureRow(DateTime Local, ApiEventKind Kind, string Data, object? Payload = null)
{
    public long Index { get; init; } = (Local.Ticks / 10) % 1_000_000_000_000_000;
    public int Repeat { get; init; }
    public string? EventName { get; init; }
    public int? EventId { get; init; }
}

// Writes hourly event files into <temp root>/<yyyyMMdd>/<device>/ in the producer's dialect: every field quoted
// except the three numbers, '"' doubled and '\' escaped.
internal sealed class EventFileFixture : IDisposable
{
    public const string DeviceId = "agx003";

    public static readonly TimeZoneInfo Denver = TimeZoneInfo.FindSystemTimeZoneById("America/Denver");

    public EventFileFixture() => Directory.CreateDirectory(Root);

    public string Root { get; } = Path.Combine(Path.GetTempPath(), "atevents-" + Guid.NewGuid().ToString("N"));

    public string DeviceDirectory(DateOnly day) =>
        Path.Combine(Root, day.ToString("yyyyMMdd", CultureInfo.InvariantCulture), DeviceId);

    public string HourFile(DateOnly day, int hour) => Path.Combine(DeviceDirectory(day),
        $"{day:yyyyMMdd}_{DeviceId}_h{hour:00}_events.csv");

    // Rows go to the file of the hour of their local time and the given day (the producer's own day folder).
    public void Write(DateOnly day, params FixtureRow[] rows)
    {
        foreach (var hour in rows.GroupBy(r => r.Local.Hour))
            WriteHour(day, hour.Key, hour);
    }

    public void WriteHour(DateOnly day, int hour, IEnumerable<FixtureRow> rows)
    {
        var sb = new StringBuilder("\"Time\",\"Index\",\"EventId\",\"EventName\",\"Data\",\"Repeat\"\n");
        foreach (var row in rows)
        {
            sb.Append(Quote(PythonTime(row.Local))).Append(',')
                .Append(row.Index.ToString(CultureInfo.InvariantCulture)).Append(',')
                .Append((row.EventId ?? (int)row.Kind).ToString(CultureInfo.InvariantCulture)).Append(',')
                .Append(Quote(row.EventName ?? $"ApiEventKind.{char.ToLowerInvariant(row.Kind.ToString()[0])}{row.Kind.ToString()[1..]}"))
                .Append(',').Append(Quote(row.Data)).Append(',')
                .Append(row.Repeat.ToString(CultureInfo.InvariantCulture)).Append('\n');
        }

        WriteRaw(day, hour, sb.ToString());
    }

    public void WriteRaw(DateOnly day, int hour, string content)
    {
        Directory.CreateDirectory(DeviceDirectory(day));
        File.WriteAllText(HourFile(day, hour), content);
    }

    // str(datetime): the fraction is omitted when the microsecond is zero.
    public static string PythonTime(DateTime local) =>
        local.Ticks % TimeSpan.TicksPerSecond == 0
            ? local.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
            : local.ToString("yyyy-MM-dd HH:mm:ss.ffffff", CultureInfo.InvariantCulture);

    // datetime.now().timestamp() for the naive local time: whole seconds plus microsecond / 1e6, Python's formula.
    public static double WireWhen(DateTime local)
    {
        var utc = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), Denver);
        var seconds = (utc.Ticks - DateTime.UnixEpoch.Ticks) / TimeSpan.TicksPerSecond;
        var micros = (utc.Ticks % TimeSpan.TicksPerSecond) / 10;
        return seconds + micros / 1e6;
    }

    private static string Quote(string value) =>
        "\"" + value.Replace("\\", "\\\\").Replace("\"", "\"\"") + "\"";

    public void Dispose()
    {
        if (Directory.Exists(Root))
            Directory.Delete(Root, recursive: true);
    }
}

// Reprs copied from the sample days, parameterized.
internal static class Rows
{
    public static FixtureRow SessionStarted(DateTime t, string id) => new(t, ApiEventKind.SessionStarted,
        $"{{'session_id': '{id}', 'is_analysis_deferred': True}}",
        new ApiSessionStartedPayload { SessionId = id, IsAnalysisDeferred = true });

    public static FixtureRow SessionEnded(DateTime t, string id) => new(t, ApiEventKind.SessionEnded,
        $"{{'session_id': '{id}', 'capture_trial_count': 1, 'analysis_trial_count': 1, 'failed_trial_count': 0}}",
        new ApiSessionEndedPayload { SessionId = id, CaptureTrialCount = 1, AnalysisTrialCount = 1 });

    public static FixtureRow TrialStarted(DateTime t, string session, int trial) => new(t, ApiEventKind.TrialStarted,
        $"{{'session_id': '{session}', 'trial_id': {trial}, 'reason': 'load_cell_engaged_when_in_cage'}}",
        new ApiTrialStartedPayload { SessionId = session, TrialId = trial, Reason = "load_cell_engaged_when_in_cage" });

    public static FixtureRow TrialCaptureEnded(DateTime t, string session, int trial) =>
        new(t, ApiEventKind.TrialCaptureEnded, $"{{'session_id': '{session}', 'trial_id': {trial}}}",
            new ApiSessionTrialPayload { SessionId = session, TrialId = trial });

    public static FixtureRow TrialEnded(DateTime t, string session, int trial) => new(t, ApiEventKind.TrialEnded,
        $"{{'session_id': '{session}', 'trial_id': {trial}, 'result': <CaptureAnalysisResult.ANALYSIS_SUCCEEDED: 'analysis_succeeded'>}}",
        new ApiTrialEndedPayload { SessionId = session, TrialId = trial, Result = "analysis_succeeded" });

    public static FixtureRow BatchStarted(DateTime t, string session, string batch) =>
        new(t, ApiEventKind.BatchAnalysisStarted,
            $"{{'session_id': '{session}', 'batch_id': '{batch}', 'analysis_trial_count': 1}}",
            new ApiBatchAnalysisStartedPayload { SessionId = session, BatchId = batch, AnalysisTrialCount = 1 });

    public static FixtureRow BatchEnded(DateTime t, string session, string batch) =>
        new(t, ApiEventKind.BatchAnalysisEnded,
            $"{{'session_id': '{session}', 'batch_id': '{batch}', 'analysis_trial_count': 1, 'failed_trial_count': 0}}",
            new ApiBatchAnalysisEndedPayload { SessionId = session, BatchId = batch, AnalysisTrialCount = 1 });

    public static FixtureRow IntertrialResponse(DateTime t, string session, int trial, string batch, int food = 0) =>
        new(t, ApiEventKind.IntertrialResponse,
            $"{{'session_id': '{session}', 'trial_id': {trial}, 'batch_id': '{batch}', 'response_data': IntertrialResponse(rh_max_vp_list=[(6.6153940369911926, -12.325460047366025, -0.41528258097935034)], reach_events=[ReachEvent(init=785, end=883, max=878, method='tongue', outcome='dropped', delay_since_presented=5.233333333333333)], other_events=[], hand_events=[], food_consumed={food}, successful_reaches=0, pellets_presented=1, total_reaches=1)}}",
            new ApiIntertrialResponsePayload
            {
                SessionId = session, TrialId = trial, BatchId = batch,
                ResponseData = new IntertrialResponse
                {
                    RhMaxVpList = [[6.6153940369911926, -12.325460047366025, -0.41528258097935034]],
                    ReachEvents =
                    [
                        new ReachEvent
                        {
                            Init = 785, End = 883, Max = 878, Method = "tongue", Outcome = "dropped",
                            DelaySincePresented = 5.233333333333333
                        }
                    ],
                    FoodConsumed = food,
                    TotalReaches = 1
                }
            });

    public static FixtureRow AnimalSelected(DateTime t, string id, string name = "Lingo002") =>
        new(t, ApiEventKind.AnimalSelected,
            $"{{'identifier': '{id}', 'name': '{name}', 'dcs_send_x': 2.5, 'dcs_send_y': 11.5, 'dcs_send_z': -8.0, 'target_y_limit': None}}",
            new ApiAnimalStatus { Identifier = id, Name = name, DcsSendX = 2.5, DcsSendY = 11.5, DcsSendZ = -8.0 });

    public static FixtureRow DayStarted(DateTime localMidnight, DateOnly day) => new(localMidnight.AddSeconds(1),
        ApiEventKind.DayStarted,
        $"{{'date': {EventFileFixture.WireWhen(localMidnight).ToString("0.0", CultureInfo.InvariantCulture)}, 'day_path': '/data/{day:yyyyMMdd}/agx003'}}",
        new ApiDayStartedPayload { Date = EventFileFixture.WireWhen(localMidnight) });

    public static FixtureRow DayReachCount(DateTime t, int count) => new(t, ApiEventKind.DayReachCountChanged,
        $"{{'change': 1, 'count': {count}}}", new ApiCountChangePayload { Change = 1, Count = count });

    public static FixtureRow ReachCount(DateTime t, ApiEventKind kind, int count) => new(t, kind,
        $"{{'change': 1, 'count': {count}}}", new ApiCountChangePayload { Change = 1, Count = count });

    public static FixtureRow Alarm(DateTime t, bool active) => new(t, ApiEventKind.AlarmChanged,
        $"{{'alarm_id': <ApiAlarmKind.animalMissing: 201>, 'is_active': {(active ? "True" : "False")}, 'is_enabled': True, 'is_auto_resume_enabled': True, 'is_stop_condition': False}}",
        new ApiAlarmStatus
        {
            AlarmId = ApiAlarmKind.AnimalMissing, IsActive = active, IsEnabled = true, IsAutoResumeEnabled = true
        });

    public static FixtureRow Clamp(DateTime t, ApiEventKind kind, double intensity = 50) => new(t, kind,
        $"{{'intensity': {intensity.ToString("0.0", CultureInfo.InvariantCulture)}}}",
        new ApiIntensityPayload { Intensity = intensity });

    public static FixtureRow Tone(DateTime t) => new(t, ApiEventKind.AutoClampPlayReleaseTone,
        "{'frequency': 7000, 'duration': 0.5}", new ApiReleaseTonePayload { Frequency = 7000, Duration = 0.5 });

    public static FixtureRow AutoClampEnabled(DateTime t, bool enabled) => new(t, ApiEventKind.AutoClampEnabledChanged,
        $"{{'is_enabled': {(enabled ? "True" : "False")}}}", new ApiIsEnabledPayload { IsEnabled = enabled });

    public static FixtureRow ApplicationLaunched(DateTime t) => new(t, ApiEventKind.ApplicationLaunched,
        "{'version': '2.1.77.dev1+gfc6d5d48'}", new ApiVersionPayload { Version = "2.1.77.dev1+gfc6d5d48" });

    public static FixtureRow Status(DateTime t, string animal, string? session, DateOnly day, int presented,
        int dayPresented, bool autoClamp = false) => new(t, ApiEventKind.SystemStatus,
        $"{{'application_mode': <ApiApplicationMode.IN_TRAINING: 300>, 'training_mode': <ApiTrainingMode.MANUAL: 100>, 'animal': {{'identifier': '{animal}', 'name': 'Lingo002', 'dcs_send_x': 2.5, 'dcs_send_y': 11.5, 'dcs_send_z': -8.0, 'target_y_limit': None, 'reach_status_total': {{'pellets_presented': {presented}, 'pellets_consumed': 0, 'reaches': 0, 'successful_reaches': 0}}, 'reach_status_day': {{'pellets_presented': {dayPresented}, 'pellets_consumed': 0, 'reaches': 0, 'successful_reaches': 0}}}}, 'project': {{'day_path': '/data/{day:yyyyMMdd}/agx003', 'trial_id': 1, 'session_id': '{session ?? ""}'}}, 'behavior': {{'baseline_magnet_intensity': 63.0, 'is_auto_clamp_enabled': {(autoClamp ? "True" : "False")}}}, 'alarms': [], 'detectors': []}}",
        new ApiSystemStatus
        {
            ApplicationMode = ApiApplicationMode.InTraining,
            TrainingMode = ApiTrainingMode.Manual,
            Animal = new ApiAnimalStatus
            {
                Identifier = animal, Name = "Lingo002", DcsSendX = 2.5, DcsSendY = 11.5, DcsSendZ = -8.0,
                ReachStatusTotal = new ApiReachStatus { PelletsPresented = presented },
                ReachStatusDay = new ApiReachStatus { PelletsPresented = dayPresented }
            },
            Project = new ApiProjectStatus { DayPath = $"/data/{day:yyyyMMdd}/agx003", TrialId = 1, SessionId = session ?? "" },
            Behavior = new ApiBehaviorStatus { BaselineMagnetIntensity = 63.0, IsAutoClampEnabled = autoClamp }
        });
}
