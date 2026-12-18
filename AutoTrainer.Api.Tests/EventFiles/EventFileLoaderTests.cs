using System.Text.Json;
using AutoTrainer.Api.ApiTypes;
using AutoTrainer.Api.CommandQueue;
using AutoTrainer.Api.Contracts;
using AutoTrainer.Api.Data;
using AutoTrainer.Api.Data.Stores;
using AutoTrainer.Api.Endpoints;
using AutoTrainer.Api.EventFiles;
using AutoTrainer.Api.Hub;
using AutoTrainer.Api.Models;
using AutoTrainer.Api.Recording;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Xunit;
using Entities = AutoTrainer.Api.Data.Entities;

namespace AutoTrainer.Api.Tests.EventFiles;

// Real stores, the device's Configuration set, Denver, and the clock on a later day.
internal sealed class LoaderRig : IDisposable
{
    public const string Mouse = "62c8d0c7-48bf-4b65-baa2-51709a141fad";

    public LoaderRig(DateTimeOffset? now = null, Func<IEventRecorder, IEventRecorder>? wrapRecorder = null,
        IDeviceDataStore? deviceStore = null, bool configure = true)
    {
        Time = new FakeTimeProvider(now ?? new DateTimeOffset(2026, 11, 20, 18, 0, 0, TimeSpan.Zero));
        Time.SetLocalTimeZone(EventFileFixture.Denver);

        Hub = new Mock<IHubContext<MessageHub, IMessageHub>>();
        var hubClients = new Mock<IHubClients<IMessageHub>>();
        hubClients.Setup(c => c.All).Returns(new Mock<IMessageHub>().Object);
        Hub.Setup(h => h.Clients).Returns(hubClients.Object);
        Device = new AutotrainerDevice(new Mock<ICommandTaskQueue>().Object, Hub.Object,
            NullLogger<AutotrainerDevice>.Instance, Stores.Device, Stores.Animal,
            new EventRecorder(Stores.Animal, Stores.Device, NullLogger<EventRecorder>.Instance), Time);
        if (configure)
            Device.Configuration.ApplyStatus(new ApiSystemConfiguration
            {
                DeviceId = EventFileFixture.DeviceId, DataLocation = Files.Root
            });

        IEventRecorder recorder = new EventRecorder(Stores.Animal, Stores.Device, NullLogger<EventRecorder>.Instance);
        Recorder = wrapRecorder?.Invoke(recorder) ?? recorder;
        Loader = new EventFileLoader(Device, deviceStore ?? Stores.Device, Recorder, Time,
            NullLogger<EventFileLoader>.Instance);
    }

    public Mock<IHubContext<MessageHub, IMessageHub>> Hub { get; }
    public TestStores Stores { get; } = new();
    public EventFileFixture Files { get; } = new();
    public FakeTimeProvider Time { get; }
    public AutotrainerDevice Device { get; }
    public IEventRecorder Recorder { get; }
    public EventFileLoader Loader { get; }

    public Task<EventLoadResult> LoadAsync(DateOnly day, CancellationToken ct = default) =>
        Loader.LoadAsync(new EventLoadRequest(day), ct);

    public AnimalDbContext Animal() => Stores.AnimalDb(Mouse);

    public async Task<List<Entities.EventLoadRun>> RunsAsync()
    {
        await using var db = Stores.DeviceDb();
        return await db.EventLoadRuns.OrderBy(r => r.Id).ToListAsync();
    }

    public void Dispose()
    {
        Stores.Dispose();
        Files.Dispose();
    }
}

public class EventFileLoaderTests
{
    private const string Mouse = LoaderRig.Mouse;
    private const string S1 = "11111111-1111-4111-8111-111111111111";
    private const string S2 = "22222222-2222-4222-8222-222222222222";
    private const string S0 = "00000000-0000-4000-8000-000000000000";
    private const string Batch = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa";

    private static readonly DateOnly Day = new(2026, 11, 11);
    private static readonly DateOnly NextDay = Day.AddDays(1);

    private static DateTime L(int hour, int minute, int second = 0, int micros = 0) =>
        new DateTime(2026, 11, 11, hour, minute, second).AddTicks(micros * 10L);

    private static DateTime N(int hour, int minute, int second = 0) => new(2026, 11, 12, hour, minute, second);

    // A complete session in the target day, with a trial, a batch and an intertrial response.
    private static FixtureRow[] CompleteSession(string s, int hour) =>
    [
        Rows.SessionStarted(L(hour, 0, 0, 100), s),
        Rows.TrialStarted(L(hour, 0, 1), s, 1),
        Rows.TrialCaptureEnded(L(hour, 0, 4), s, 1),
        Rows.TrialEnded(L(hour, 0, 5), s, 1),
        Rows.BatchStarted(L(hour, 0, 6), s, Batch + hour),
        Rows.IntertrialResponse(L(hour, 0, 7), s, 1, Batch + hour),
        Rows.BatchEnded(L(hour, 0, 8), s, Batch + hour),
        Rows.SessionEnded(L(hour, 0, 9), s)
    ];

    private static void WriteBasicDay(LoaderRig rig)
    {
        rig.Files.Write(Day,
        [
            Rows.DayStarted(L(0, 0), Day),
            Rows.Status(L(0, 0, 10), Mouse, null, Day, 100, 0, autoClamp: true),
            Rows.AnimalSelected(L(0, 0, 20), Mouse),
            .. CompleteSession(S1, 1),
            Rows.Clamp(L(2, 0, 1), ApiEventKind.AutoClampEngaged, 100),
            Rows.Tone(L(2, 0, 2)),
            Rows.Clamp(L(2, 0, 3), ApiEventKind.AutoClampDisengaged, 63),
            Rows.DayReachCount(L(2, 5), 1),
            Rows.Alarm(L(3, 0), true)
        ]);
    }

    [Fact]
    public async Task WholeDay_RecordsEveryPersistedKind_AndCountsThem()
    {
        using var rig = new LoaderRig();
        WriteBasicDay(rig);

        var result = await rig.LoadAsync(Day);

        Assert.True(result.TimeZoneVerified);
        Assert.Equal(4, result.FilesRead.Count);
        Assert.Equal(20, result.MissingHours.Count);
        Assert.Empty(result.Problems);
        Assert.Equal(1, result.Kinds[ApiEventKind.SessionStarted].Recorded);
        Assert.Equal(1, result.Kinds[ApiEventKind.DayStarted].Skipped);

        await using var db = rig.Animal();
        var session = await db.Sessions.SingleAsync();
        Assert.NotNull(session.EndedAt);
        Assert.Single(await db.Trials.ToListAsync());
        Assert.Single(await db.BatchAnalyses.ToListAsync());
        Assert.Single(await db.IntertrialResults.ToListAsync());
        var attempt = await db.AutoClampAttempts.SingleAsync();
        Assert.NotNull(attempt.EngagedAt);
        Assert.NotNull(attempt.DisengagedAt);
        Assert.NotEmpty(await db.ReachStatusDays.ToListAsync());
        Assert.Single(await db.AnimalHistory.ToListAsync());
        await using var device = rig.Stores.DeviceDb();
        Assert.Single(await device.AlarmHistory.ToListAsync());
    }

    [Fact]
    public async Task Repeat_ChangesNothing()
    {
        using var rig = new LoaderRig();
        WriteBasicDay(rig);
        await rig.LoadAsync(Day);
        var before = await SnapshotAsync(rig);

        await rig.LoadAsync(Day);

        Assert.Equal(before, await SnapshotAsync(rig));
    }

    private static FixtureRow[] Trial(int hour, int trial, string session = S1) =>
    [
        Rows.TrialStarted(L(hour, 0, 1), session, trial),
        Rows.TrialCaptureEnded(L(hour, 0, 5), session, trial)
    ];

    // Events in, session filter out. Either path alone finds the session whose trial engaged nothing (S1), and not
    // the one whose trial did (S2).
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnEvasion_IsFoundFromLiveEventsAlone_AndFromALoadAlone(bool live)
    {
        using var rig = new LoaderRig();
        FixtureRow[] day =
        [
            Rows.Status(L(0, 0, 10), Mouse, null, Day, 100, 0, autoClamp: true),
            Rows.SessionStarted(L(0, 59), S1), .. Trial(1, 1),
            Rows.IntertrialResponse(L(1, 10), S1, 1, Batch, food: 1), Rows.SessionEnded(L(1, 20), S1),
            Rows.SessionStarted(L(1, 59), S2), .. Trial(2, 1, S2)[..1],
            Rows.Clamp(L(2, 0, 2), ApiEventKind.AutoClampEngaged, 100),
            Rows.Clamp(L(2, 0, 4), ApiEventKind.AutoClampDisengaged, 63), .. Trial(2, 1, S2)[1..],
            Rows.IntertrialResponse(L(2, 10), S2, 1, Batch, food: 1), Rows.SessionEnded(L(2, 20), S2)
        ];
        rig.Files.Write(Day, day);

        if (live)
            await RaiseLiveAsync(rig.Device, day);
        else
            await rig.LoadAsync(Day);

        var found = await rig.Stores.Animal.GetSessionsAsync(Mouse,
            new SessionFilter(AutoClampEvasion: AutoClampEvasion.Confirmed), PageRequest.From(null, null));
        var session = Assert.Single(found.Items);
        Assert.Equal((S1, 1, 0, 0), (session.Identifier, session.AutoClampEvasionCount,
            session.AutoClampUndeterminedCount, session.AutoClampAttemptCount));
    }

    private static async Task<List<bool?>> AutoClampStatesAsync(LoaderRig rig)
    {
        await using var db = rig.Animal();
        return await db.Trials.OrderBy(t => t.Identifier).Select(t => t.AutoClampEnabled).ToListAsync();
    }

    // Live missed the setting before trial 1 and the switch-off before trial 3; the files have both.
    [Fact]
    public async Task AutoClampState_IsFilledInAndCorrectedByALoad_WithoutAConflict()
    {
        using var rig = new LoaderRig();
        var learned = Rows.Status(L(0, 0, 10), Mouse, null, Day, 100, 0, autoClamp: true);
        var turnedOff = Rows.AutoClampEnabled(L(2, 30), false);
        FixtureRow[] day =
        [
            learned, Rows.AnimalSelected(L(0, 0, 20), Mouse), Rows.SessionStarted(L(0, 30), S1),
            .. Trial(1, 1), Rows.AutoClampEnabled(L(1, 30), true), .. Trial(2, 2), turnedOff, .. Trial(3, 3),
            Rows.SessionEnded(L(4, 0), S1)
        ];
        rig.Files.Write(Day, day);

        await RaiseLiveAsync(rig.Device, day.Where(r => r != learned && r != turnedOff));
        Assert.Equal([null, true, true], await AutoClampStatesAsync(rig));

        var result = await rig.LoadAsync(Day);

        Assert.Empty(result.Conflicts);
        Assert.Equal([true, true, false], await AutoClampStatesAsync(rig));
    }

    [Fact]
    public async Task AutoClampState_KnownLive_SurvivesALoadThatCannotTell()
    {
        using var rig = new LoaderRig();
        FixtureRow[] day =
        [
            Rows.AnimalSelected(L(0, 0, 20), Mouse), Rows.SessionStarted(L(0, 30), S1), .. Trial(1, 1),
            Rows.SessionEnded(L(4, 0), S1)
        ];
        rig.Files.Write(Day, day);
        await RaiseLiveAsync(rig.Device, [Rows.AutoClampEnabled(L(0, 0, 10), false), .. day]);
        Assert.Equal([false], await AutoClampStatesAsync(rig));

        await rig.LoadAsync(Day);

        Assert.Equal([false], await AutoClampStatesAsync(rig));
    }

    [Fact]
    public async Task AutoClampState_IsUnknownAfterAProducerRestart_UntilTheNextReport()
    {
        using var rig = new LoaderRig();
        rig.Files.Write(Day,
        [
            Rows.Status(L(0, 0, 10), Mouse, null, Day, 100, 0, autoClamp: false), Rows.SessionStarted(L(0, 30), S1),
            .. Trial(1, 1), Rows.ApplicationLaunched(L(1, 30)), .. Trial(2, 2),
            Rows.Status(L(2, 30), Mouse, S1, Day, 100, 0, autoClamp: true), .. Trial(3, 3), Rows.SessionEnded(L(4, 0), S1)
        ]);

        await rig.LoadAsync(Day);

        Assert.Equal([false, null, true], await AutoClampStatesAsync(rig));
    }

    private static async Task<string> SnapshotAsync(LoaderRig rig)
    {
        await using var db = rig.Animal();
        var parts = new List<object>
        {
            await db.Sessions.Select(s => new { s.Identifier, s.UpdatedAt, s.FirstEventAt }).ToListAsync(),
            await db.Trials.Select(t => new { t.Id, t.UpdatedAt }).ToListAsync(),
            await db.BatchAnalyses.Select(b => new { b.Id, b.UpdatedAt }).ToListAsync(),
            await db.IntertrialResults.Select(r => new { r.Id, r.UpdatedAt }).ToListAsync(),
            await db.AutoClampAttempts.Select(a => new { a.Id, a.UpdatedAt }).ToListAsync(),
            await db.ReachStatusTotals.Select(r => new { r.Id, r.UpdatedAt }).ToListAsync(),
            await db.ReachStatusDays.Select(r => new { r.Id, r.UpdatedAt }).ToListAsync(),
            await db.AnimalHistory.Select(r => new { r.Id, r.UpdatedAt }).ToListAsync()
        };
        return JsonSerializer.Serialize(parts);
    }

    [Fact]
    public async Task SessionTailFromTheDayBefore_IsSkipped_AndTheNewSessionLoaded()
    {
        using var rig = new LoaderRig();
        rig.Files.Write(Day,
        [
            Rows.Status(L(0, 0, 1), Mouse, S0, Day, 1, 0),
            Rows.TrialEnded(L(0, 0, 2), S0, 9),
            Rows.Clamp(L(0, 0, 3), ApiEventKind.AutoClampEngaged),
            .. CompleteSession(S1, 0)[..1],
            Rows.BatchEnded(L(0, 1), S0, "late-batch"),
            .. CompleteSession(S1, 0)[1..]
        ]);

        var result = await rig.LoadAsync(Day);

        Assert.Equal(1, result.Kinds[ApiEventKind.TrialEnded].Skipped);
        Assert.Equal(1, result.Kinds[ApiEventKind.AutoClampEngaged].Skipped);
        Assert.Equal(1, result.Kinds[ApiEventKind.BatchAnalysisEnded].Skipped);
        await using var db = rig.Animal();
        Assert.Equal([S1], await db.Sessions.Select(s => s.Identifier).ToListAsync());
        Assert.Empty(await db.AutoClampAttempts.ToListAsync());
    }

    [Fact]
    public async Task SessionAcrossMidnight_IsFinishedFromTheNextDay_AndNothingElseOfItIsRecorded()
    {
        using var rig = new LoaderRig();
        rig.Files.Write(Day,
        [
            Rows.AnimalSelected(L(23, 0), Mouse),
            Rows.SessionStarted(L(23, 50), S1),
            Rows.TrialStarted(L(23, 55), S1, 1)
        ]);
        rig.Files.Write(NextDay,
        [
            Rows.Alarm(N(0, 1), true),
            Rows.TrialEnded(N(0, 2), S1, 1),
            Rows.SessionEnded(N(0, 3), S1),
            Rows.SessionStarted(N(0, 4), S2),
            Rows.TrialStarted(N(0, 5), S2, 1),
            Rows.Alarm(N(0, 6), false)
        ]);

        var result = await rig.LoadAsync(Day);

        Assert.Contains(rig.Files.HourFile(NextDay, 0), result.FilesRead);
        Assert.Empty(result.UnclosedSessions);
        await using var db = rig.Animal();
        var session = await db.Sessions.SingleAsync();
        Assert.Equal(S1, session.Identifier);
        Assert.NotNull(session.EndedAt);
        Assert.NotNull((await db.Trials.SingleAsync()).EndedAt);
        await using var device = rig.Stores.DeviceDb();
        Assert.Empty(await device.AlarmHistory.ToListAsync());
    }

    [Fact]
    public async Task UnclosedSession_IsNotRecorded_WithOrWithoutANextDay()
    {
        foreach (var withNextDay in new[] { true, false })
        {
            using var rig = new LoaderRig();
            rig.Files.Write(Day,
            [
                Rows.AnimalSelected(L(22, 0), Mouse),
                Rows.Alarm(L(22, 1), true),
                Rows.SessionStarted(L(23, 50), S1),
                Rows.TrialStarted(L(23, 55), S1, 1)
            ]);
            if (withNextDay)
                rig.Files.Write(NextDay, Rows.Alarm(N(0, 1), false));

            var result = await rig.LoadAsync(Day);

            Assert.Equal([S1], result.UnclosedSessions);
            await using var db = rig.Animal();
            Assert.Empty(await db.Sessions.ToListAsync());
            await using var device = rig.Stores.DeviceDb();
            Assert.Single(await device.AlarmHistory.ToListAsync());
        }
    }

    [Fact]
    public async Task RejectedNextDayClose_LeavesTheSessionUnclosed_AndIsReportedOnce()
    {
        // The next day is the fall-back day, and the only close is in the repeated hour.
        var target = new DateOnly(2026, 10, 31);
        using var rig = new LoaderRig();
        rig.Files.Write(target,
        [
            Rows.AnimalSelected(new DateTime(2026, 10, 31, 23, 0, 0), Mouse),
            Rows.SessionStarted(new DateTime(2026, 10, 31, 23, 50, 0), S1)
        ]);
        rig.Files.Write(target.AddDays(1), Rows.SessionEnded(new DateTime(2026, 11, 1, 1, 30, 0), S1));

        var result = await rig.LoadAsync(target);

        Assert.Equal([S1], result.UnclosedSessions);
        var problem = Assert.Single(result.Problems);
        Assert.Equal((EventLoadProblemKind.AmbiguousTime, rig.Files.HourFile(target.AddDays(1), 1), 2),
            (problem.Kind, problem.File, problem.Line));
    }

    [Theory]
    [InlineData("unterminated")]
    [InlineData("header")]
    [InlineData("garbled")]
    public async Task UnreadableNextDaySource_IsReportedOnce_BesideTheUnclosedSession(string how)
    {
        using var rig = new LoaderRig();
        rig.Files.Write(Day,
        [
            Rows.AnimalSelected(L(23, 0), Mouse),
            Rows.SessionStarted(L(23, 50), S1)
        ]);

        switch (how)
        {
            case "unterminated":
                rig.Files.WriteRaw(NextDay, 0, "\"Time\",\"Index\",\"EventId\",\"EventName\",\"Data\",\"Repeat\"\n" +
                    "\"2026-11-12 00:00:01\",1,1332,\"ApiEventKind.sessionEnded\",\"{'session_id': \n");
                break;
            case "header":
                rig.Files.WriteRaw(NextDay, 0, "\"Time\",\"Index\"\n\"2026-11-12 00:00:01\",1\n");
                break;
            default:
                rig.Files.Write(NextDay, Rows.SessionEnded(N(0, 1), S1) with { EventName = "ApiEventKind.sess!onEnded" });
                break;
        }

        var result = await rig.LoadAsync(Day);

        Assert.Equal([S1], result.UnclosedSessions);
        var problem = Assert.Single(result.Problems);
        Assert.Equal(how == "garbled" ? EventLoadProblemKind.UnknownKind : EventLoadProblemKind.FileUnreadable,
            problem.Kind);
        Assert.Equal(rig.Files.HourFile(NextDay, 0), problem.File);
    }

    [Fact]
    public async Task NextDayFailures_AroundAnAcceptedClose_AreEachReportedOnce()
    {
        using var rig = new LoaderRig();
        rig.Files.Write(Day,
        [
            Rows.AnimalSelected(L(23, 0), Mouse),
            Rows.SessionStarted(L(23, 50), S1)
        ]);
        rig.Files.Write(NextDay,
        [
            Rows.Alarm(N(0, 1), true) with { EventName = "ApiEventKind.bogus" },
            Rows.SessionEnded(N(1, 0), S1)
        ]);
        rig.Files.WriteRaw(NextDay, 2, "\"Time\"\n");

        var result = await rig.LoadAsync(Day);

        Assert.Empty(result.UnclosedSessions);
        Assert.Single(result.Problems, p => p.Kind == EventLoadProblemKind.UnknownKind);
        Assert.DoesNotContain(result.Problems, p => p.File == rig.Files.HourFile(NextDay, 2));
    }

    [Fact]
    public async Task KnownNoSession_ClearsAStaleAttemptSession()
    {
        using var rig = new LoaderRig();
        FixtureRow[] day =
        [
            Rows.AnimalSelected(L(1, 0), Mouse),
            Rows.SessionStarted(L(1, 1), S1),
            Rows.SessionEnded(L(1, 2), S1),
            Rows.Clamp(L(1, 3), ApiEventKind.AutoClampEngaged),
            Rows.Clamp(L(1, 4), ApiEventKind.AutoClampDisengaged)
        ];
        rig.Files.Write(Day, day);

        // Live missed the sessionEnded and filed the attempt under S1.
        await rig.Stores.Animal.ApplySessionStartedAsync(Mouse, S1, EventTime.RoundToMilliseconds(Utc(L(1, 1))), true);
        await rig.Stores.Animal.ApplyAutoClampEventAsync(Mouse, ApiEventKind.AutoClampEngaged,
            new AutoClampEventValues(S1, Identity(day[3])) { SessionKnown = true });

        await rig.LoadAsync(Day);

        await using var db = rig.Animal();
        var attempt = await db.AutoClampAttempts.SingleAsync();
        Assert.Null(attempt.SessionId);
        Assert.NotNull(attempt.DisengagedAt);
    }

    private static DateTime Utc(DateTime local) =>
        TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), EventFileFixture.Denver);

    private static EventIdentity Identity(FixtureRow row) =>
        new(EventTime.RoundToMilliseconds(Utc(row.Local)), row.Index);

    [Fact]
    public async Task LifecycleRowsAtAnInvalidTime_AreReportedOnce_AndNeverLoadAPartialSession()
    {
        const string s3 = "33333333-3333-4333-8333-333333333333";
        var fallBack = new DateOnly(2026, 11, 1);
        DateTime T(int hour, int minute) => new(2026, 11, 1, hour, minute, 0);

        using var rig = new LoaderRig();
        rig.Files.Write(fallBack,
        [
            Rows.AnimalSelected(T(0, 10), Mouse),
            Rows.SessionStarted(T(0, 20), S1),
            Rows.TrialStarted(T(0, 30), S1, 1),
            // The repeated hour: a superseding start and S1's own close, both rejected.
            Rows.SessionStarted(T(1, 30), S2),
            Rows.SessionEnded(T(1, 40), S1),
            Rows.TrialStarted(T(2, 30), S2, 1),
            // S3's start supersedes S1, which the ledger still holds as current.
            Rows.SessionStarted(T(3, 0), s3),
            Rows.SessionEnded(T(3, 10), s3)
        ]);

        var result = await rig.LoadAsync(fallBack);

        Assert.Equal(2, result.Problems.Count(p => p.Kind == EventLoadProblemKind.AmbiguousTime));
        Assert.Empty(result.UnclosedSessions);
        await using var db = rig.Animal();
        Assert.Equal([S1, s3], (await db.Sessions.Select(s => s.Identifier).ToListAsync()).Order());
        Assert.Null((await db.Sessions.SingleAsync(s => s.Identifier == S1)).EndedAt);
        Assert.Equal([S1], await db.Trials.Select(t => t.Session!.Identifier).ToListAsync());
    }

    [Fact]
    public async Task SpringForwardGapRows_AreReportedAsInvalidTime()
    {
        var springDay = new DateOnly(2026, 3, 8);
        using var rig = new LoaderRig();
        rig.Files.WriteHour(springDay, 2, [Rows.SessionStarted(new DateTime(2026, 3, 8, 2, 30, 0), S1)]);

        var result = await rig.LoadAsync(springDay);

        Assert.Equal(EventLoadProblemKind.InvalidTime, Assert.Single(result.Problems).Kind);
        Assert.Empty(result.UnclosedSessions);
    }

    [Fact]
    public async Task NextDayIsToday_IsStillReadToCloseTheSession()
    {
        using var rig = new LoaderRig(now: new DateTimeOffset(2026, 11, 12, 18, 0, 0, TimeSpan.Zero));
        rig.Files.Write(Day, [Rows.AnimalSelected(L(23, 0), Mouse), Rows.SessionStarted(L(23, 50), S1)]);
        rig.Files.Write(NextDay, Rows.SessionEnded(N(0, 3), S1));

        var result = await rig.LoadAsync(Day);

        Assert.Empty(result.UnclosedSessions);
        await using var db = rig.Animal();
        Assert.Single(await db.Sessions.ToListAsync());
    }

    [Fact]
    public async Task CurrentAndFutureDays_AreRefused_AndSavedAsRefused()
    {
        using var rig = new LoaderRig(now: new DateTimeOffset(2026, 11, 20, 18, 0, 0, TimeSpan.Zero));

        foreach (var day in new[] { new DateOnly(2026, 11, 20), new DateOnly(2026, 11, 21) })
            await Assert.ThrowsAsync<EventLoadException>(() => rig.LoadAsync(day));

        var runs = await rig.RunsAsync();
        Assert.Equal(2, runs.Count);
        Assert.All(runs, r => Assert.Equal("refused", r.Outcome));
        Assert.All(runs, r => Assert.Contains("current or a future", r.Message));

        // The day before is allowed (it fails on the missing files, not the refusal).
        var ex = await Assert.ThrowsAsync<EventLoadException>(() => rig.LoadAsync(new DateOnly(2026, 11, 19)));
        Assert.DoesNotContain("current or a future", ex.Message);
    }

    [Fact]
    public async Task CanceledWhileQueued_SavesOneCanceledRun_AndLeavesTheGateToTheFirstLoad()
    {
        var release = new TaskCompletionSource();
        var entered = new TaskCompletionSource();
        using var rig = new LoaderRig(wrapRecorder: inner => new BlockingRecorder(inner, entered, release.Task));
        WriteBasicDay(rig);

        var first = rig.LoadAsync(Day);
        await entered.Task;

        using var cts = new CancellationTokenSource();
        var second = rig.LoadAsync(Day, cts.Token);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);

        release.SetResult();
        await first;

        var runs = await rig.RunsAsync();
        Assert.Equal(["canceled", "completed"], runs.Select(r => r.Outcome));
    }

    [Fact]
    public async Task BadRows_AreCountedAndReported_AndTheLoadContinues()
    {
        using var rig = new LoaderRig();
        rig.Files.Write(Day,
        [
            Rows.Alarm(L(1, 0), true) with { EventId = 1 },
            Rows.Alarm(L(1, 1), false) with { EventName = "ApiEventKind.nope" },
            Rows.Alarm(L(1, 2), true) with { Data = "{'alarm_id': datetime(1)}" },
            Rows.Alarm(L(1, 3), false)
        ]);
        rig.Files.WriteRaw(Day, 2, "\"Time\",\"Index\",\"EventId\",\"EventName\",\"Data\",\"Repeat\"\n" +
            "\"2026-11-11 02:00:00\",x,6501,\"ApiEventKind.alarmChanged\",\"None\",0\n" +
            "\"2026-11-11 02:00:01\",1,x,\"ApiEventKind.alarmChanged\",\"None\",0\n" +
            "\"bad time\",1,6501,\"ApiEventKind.alarmChanged\",\"None\",0\n" +
            "\"2026-11-11 02:00:03\",1,6501,\"ApiEventKind.alarmChanged\",\"None\",x\n");

        var result = await rig.LoadAsync(Day);

        Assert.Equal(6, result.UnreadableRows);
        Assert.Contains(result.Problems, p => p.Kind == EventLoadProblemKind.EventIdMismatch && p.Line == 2);
        Assert.Contains(result.Problems, p => p.Kind == EventLoadProblemKind.UnknownKind && p.Line == 3);
        Assert.Contains(result.Problems, p => p.Kind == EventLoadProblemKind.UnreadablePayload && p.Line == 4);
        Assert.Equal(4, result.Problems.Count(p => p.Kind == EventLoadProblemKind.UnreadableRow));
        Assert.Equal((2, 5), (result.Kinds[ApiEventKind.AlarmChanged].Recorded,
            result.Kinds[ApiEventKind.AlarmChanged].Skipped));
    }

    [Fact]
    public async Task CorruptFile_IsReportedOnce_AndLaterFilesStillLoad()
    {
        using var rig = new LoaderRig();
        rig.Files.WriteRaw(Day, 1, "\"Time\",\"Index\",\"EventId\",\"EventName\",\"Data\",\"Repeat\"\n" +
            "\"2026-11-11 01:00:00\",1,6501,\"ApiEventKind.alarmChanged\",\"{'oops\n");
        rig.Files.Write(Day, Rows.Alarm(L(2, 0), true));

        var result = await rig.LoadAsync(Day);

        var problem = Assert.Single(result.Problems);
        Assert.Equal((EventLoadProblemKind.FileUnreadable, rig.Files.HourFile(Day, 1)), (problem.Kind, problem.File));
        Assert.Equal(1, result.Kinds[ApiEventKind.AlarmChanged].Recorded);
    }

    [Fact]
    public async Task SkippedRows_HaveNoSideEffects()
    {
        using var rig = new LoaderRig();
        rig.Files.Write(Day,
        [
            Rows.AnimalSelected(L(1, 0), Mouse),
            Rows.AnimalSelected(L(1, 1), "other") with { Data = "{'identifier': UUID(" },
            .. CompleteSession(S1, 2),
            Rows.Clamp(L(3, 0), ApiEventKind.AutoClampEngaged) with { Data = "{'intensity': " },
            Rows.Clamp(L(3, 1), ApiEventKind.AutoClampPreDisengage),
            Rows.Clamp(L(3, 2), ApiEventKind.AutoClampDisengaged),
            Rows.DayStarted(L(4, 0), Day) with { Data = "{'date': '" },
            Rows.Alarm(L(4, 1), true) with { Data = "{'alarm_id': 'not-a-number'}" },
            Rows.AnimalSelected(L(5, 0), Mouse) with { Data = "None", Payload = null },
            Rows.SessionStarted(L(5, 1), S2),
            Rows.SessionEnded(L(5, 2), S2)
        ]);

        var result = await rig.LoadAsync(Day);

        Assert.False(result.TimeZoneVerified);
        Assert.Equal(4, result.UnreadableRows);
        await using (var db = rig.Animal())
        {
            Assert.Equal([S1], await db.Sessions.Select(s => s.Identifier).ToListAsync());
            var attempt = await db.AutoClampAttempts.SingleAsync();
            Assert.Null(attempt.EngagedAt);
            Assert.NotNull(attempt.PreDisengagedAt);
        }

        Assert.False(File.Exists(rig.Stores.Storage.GetAnimalDatabasePath("other")));
        Assert.Equal(1, result.Kinds[ApiEventKind.SessionStarted].Skipped);   // S2, after the selection was cleared
    }

    [Fact]
    public async Task MissedCountChange_IsRepaired_ToEqualChronologicalIngestion()
    {
        using var rig = new LoaderRig();
        FixtureRow[] day =
        [
            Rows.DayStarted(L(0, 0), Day),
            Rows.Status(L(0, 0, 10), Mouse, null, Day, 10, 0),
            Rows.ReachCount(L(1, 0), ApiEventKind.PelletPresentedCountChanged, 11),
            Rows.ReachCount(L(1, 1), ApiEventKind.PelletConsumedCountChanged, 4),
            Rows.ReachCount(L(1, 2), ApiEventKind.PelletPresentedCountChanged, 12),
            Rows.DayReachCount(L(1, 3), 1),
            Rows.DayReachCount(L(1, 4), 2)
        ];
        rig.Files.Write(Day, day);

        await RaiseLiveAsync(rig.Device, day.Where(r => r != day[3] && r != day[5]));
        await rig.LoadAsync(Day);

        using var expected = new LoaderRig();
        expected.Files.Write(Day, day);
        await expected.LoadAsync(Day);

        Assert.Equal(await ReachRowsAsync(expected), await ReachRowsAsync(rig));
        Assert.Equal((await expected.Stores.Animal.GetReachStatusAsync(Mouse, Day)).Day,
            (await rig.Stores.Animal.GetReachStatusAsync(Mouse, Day)).Day);
    }

    internal static async Task RaiseLiveAsync(AutotrainerDevice device, IEnumerable<FixtureRow> rows)
    {
        foreach (var row in rows)
            device.OnApiEvent(new ApiEvent
            {
                Kind = row.Kind,
                When = EventFileFixture.WireWhen(row.Local),
                Index = (ulong)row.Index,
                Context = row.Payload is null ? null : JsonSerializer.SerializeToElement(row.Payload, row.Payload.GetType(),
                    JsonDefaults.CamelCase)
            });

        while (device.UpdateReader.TryRead(out var action))
            await action();
    }

    private static async Task<string> ReachRowsAsync(LoaderRig rig)
    {
        await using var db = rig.Animal();
        return JsonSerializer.Serialize(new object[]
        {
            await db.ReachStatusTotals.OrderBy(r => r.OccurredAt).ThenBy(r => r.EventIndex)
                .Select(r => new { r.PelletsPresented, r.PelletsConsumed, r.Reaches, r.SuccessfulReaches, r.ChangedField })
                .ToListAsync(),
            await db.ReachStatusDays.OrderBy(r => r.OccurredAt).ThenBy(r => r.EventIndex)
                .Select(r => new { r.PelletsPresented, r.PelletsConsumed, r.Reaches, r.SuccessfulReaches, r.Day, r.ChangedField })
                .ToListAsync()
        });
    }

    [Fact]
    public async Task LivePartialAttempt_IsMergedIntoOneCompleteAttempt()
    {
        using var rig = new LoaderRig();
        FixtureRow[] day =
        [
            Rows.AnimalSelected(L(1, 0), Mouse),
            Rows.Clamp(L(1, 1), ApiEventKind.AutoClampEngaged, 100),
            Rows.Tone(L(1, 2)),
            Rows.Clamp(L(1, 3), ApiEventKind.AutoClampPreDisengage, 20),
            Rows.Clamp(L(1, 4), ApiEventKind.AutoClampDisengaged, 63)
        ];
        rig.Files.Write(Day, day);
        await RaiseLiveAsync(rig.Device, day.Where(r => r.Kind != ApiEventKind.AutoClampEngaged));

        await rig.LoadAsync(Day);

        await using var db = rig.Animal();
        var attempts = await db.AutoClampAttempts.IgnoreQueryFilters().ToListAsync();
        var live = Assert.Single(attempts, a => a.DeletedAt is null);
        Assert.NotNull(live.EngagedAt);
        Assert.NotNull(live.ReleaseTonePlayedAt);
        Assert.NotNull(live.PreDisengagedAt);
        Assert.NotNull(live.DisengagedAt);
        Assert.Single(attempts, a => a.DeletedAt is not null);
    }

    [Fact]
    public async Task Configuration_FallsBackToTheStoredOne_AndItsAbsenceIsRefused()
    {
        using var rig = new LoaderRig(configure: false);
        WriteBasicDay(rig);

        var none = await Assert.ThrowsAsync<EventLoadException>(() => rig.LoadAsync(Day));
        Assert.Contains("No device configuration", none.Message);

        await rig.Stores.Device.AddSystemConfigurationAsync(new ApiSystemConfiguration
        {
            DeviceId = EventFileFixture.DeviceId, DataLocation = rig.Files.Root
        });
        Assert.Equal(EventFileFixture.DeviceId, (await rig.LoadAsync(Day)).DeviceId);
    }

    [Fact]
    public async Task RunRecord_HoldsTheCountsAndAResultThatRoundTrips()
    {
        using var rig = new LoaderRig();
        WriteBasicDay(rig);

        var result = await rig.LoadAsync(Day);

        var run = Assert.Single(await rig.RunsAsync());
        Assert.Equal(("job", Day, "completed"), (run.Caller, run.Day, run.Outcome));
        Assert.Equal(result.Kinds.Values.Sum(k => k.Recorded), run.Recorded);
        var back = JsonSerializer.Deserialize<EventLoadResult>(run.ResultJson!, JsonDefaults.CamelCase)!;
        Assert.Equal(result.Kinds, back.Kinds);
        Assert.Equal(result.FilesRead, back.FilesRead);
    }

    [Fact]
    public async Task ZoneMismatch_IsRefused_AndTouchesNothing()
    {
        using var rig = new LoaderRig();
        rig.Time.SetLocalTimeZone(TimeZoneInfo.Utc);
        WriteBasicDay(rig);

        var ex = await Assert.ThrowsAsync<EventLoadException>(() => rig.LoadAsync(Day));

        Assert.Contains("not midnight", ex.Message);
        Assert.False(File.Exists(rig.Stores.Storage.GetAnimalDatabasePath(Mouse)));
        var run = Assert.Single(await rig.RunsAsync());
        Assert.Equal("refused", run.Outcome);
        Assert.Null(run.ResultJson);
    }

    [Fact]
    public async Task Cancellation_AndUnexpectedFailure_AreSaved_AndPropagate()
    {
        using var cts = new CancellationTokenSource();
        var calls = 0;
        using (var rig = new LoaderRig(wrapRecorder: inner => new CallbackRecorder(inner, () =>
               {
                   if (++calls == 3)
                       cts.Cancel();
               })))
        {
            WriteBasicDay(rig);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => rig.LoadAsync(Day, cts.Token));
            Assert.Equal("canceled", Assert.Single(await rig.RunsAsync()).Outcome);
        }

        var boom = new InvalidOperationException("boom");
        using (var rig = new LoaderRig(wrapRecorder: inner => new CallbackRecorder(inner, () => throw boom)))
        {
            WriteBasicDay(rig);
            Assert.Same(boom, await Assert.ThrowsAsync<InvalidOperationException>(() => rig.LoadAsync(Day)));
            var run = Assert.Single(await rig.RunsAsync());
            Assert.Equal(("failed", "boom"), (run.Outcome, run.Message));
        }
    }

    [Fact]
    public async Task FailedSave_NeverMasksTheOutcome()
    {
        var failing = new Mock<IDeviceDataStore>();
        failing.Setup(s => s.AddEventLoadRunAsync(It.IsAny<Entities.EventLoadRun>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("disk full"));

        using var rig = new LoaderRig(deviceStore: failing.Object);
        WriteBasicDay(rig);
        Assert.NotNull(await rig.LoadAsync(Day));

        await Assert.ThrowsAsync<EventLoadException>(() => rig.LoadAsync(new DateOnly(2026, 12, 1)));
    }

    [Fact]
    public async Task Conflicts_AreListedWithTheirRow_AndTheStoredRowStays()
    {
        using var rig = new LoaderRig();
        var alarm = Rows.Alarm(L(1, 0), true);
        rig.Files.Write(Day, alarm);
        await rig.Stores.Device.AddAlarmHistoryAsync(new ApiAlarmStatus { AlarmId = ApiAlarmKind.AnimalMissing },
            Identity(alarm));

        var result = await rig.LoadAsync(Day);

        var conflict = Assert.Single(result.Conflicts);
        Assert.Equal((rig.Files.HourFile(Day, 1), 2, ApiEventKind.AlarmChanged, Identity(alarm)),
            (conflict.File, conflict.Line, conflict.EventKind, conflict.Identity));
        Assert.Contains("IsActive", conflict.Detail);
        Assert.Equal(1, result.Kinds[ApiEventKind.AlarmChanged].Conflicts);
    }

    [Fact]
    public async Task ConcurrentLoads_RunOneAfterTheOther()
    {
        var active = 0;
        var maxActive = 0;
        using var rig = new LoaderRig(wrapRecorder: inner => new CallbackRecorder(inner, () =>
        {
            var now = Interlocked.Increment(ref active);
            maxActive = Math.Max(maxActive, now);
            Thread.Sleep(1);
            Interlocked.Decrement(ref active);
        }));
        WriteBasicDay(rig);

        await Task.WhenAll(rig.LoadAsync(Day), rig.LoadAsync(Day));

        Assert.Equal(1, maxActive);
        Assert.Equal(2, (await rig.RunsAsync()).Count);
    }

    [Fact]
    public async Task NoDayStarted_LeavesTheZoneUnverified()
    {
        using var rig = new LoaderRig();
        rig.Files.Write(Day, Rows.Alarm(L(1, 0), true));

        Assert.False((await rig.LoadAsync(Day)).TimeZoneVerified);
    }

    [Fact]
    public async Task Load_HasNoLiveEffects()
    {
        using var rig = new LoaderRig();
        WriteBasicDay(rig);

        await rig.LoadAsync(Day);

        Assert.Null(rig.Device.Animal);
        Assert.Null(rig.Device.CurrentDeviceDay);
        rig.Hub.Verify(h => h.Clients, Times.Never);
    }

    private sealed class BlockingRecorder(IEventRecorder inner, TaskCompletionSource entered, Task release)
        : IEventRecorder
    {
        public async Task<RecordResult> RecordAsync(RecordedEvent evt, RecordingContext context,
            CancellationToken ct = default)
        {
            entered.TrySetResult();
            await release;
            return await inner.RecordAsync(evt, context, ct);
        }
    }

    private sealed class CallbackRecorder(IEventRecorder inner, Action onCall) : IEventRecorder
    {
        public Task<RecordResult> RecordAsync(RecordedEvent evt, RecordingContext context,
            CancellationToken ct = default)
        {
            onCall();
            return inner.RecordAsync(evt, context, ct);
        }
    }
}
