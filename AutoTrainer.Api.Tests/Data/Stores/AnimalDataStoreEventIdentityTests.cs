using AutoTrainer.Api.ApiTypes;
using AutoTrainer.Api.Data;
using AutoTrainer.Api.Data.Stores;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Entities = AutoTrainer.Api.Data.Entities;

namespace AutoTrainer.Api.Tests.Data.Stores;

public class AnimalDataStoreEventIdentityTests : IDisposable
{
    private const string SessionA = "11111111-1111-4111-8111-111111111111";
    private const string SessionB = "22222222-2222-4222-8222-222222222222";
    private const string BatchA = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa";
    private const string BatchB = "bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb";

    private readonly TestStores _stores = new();

    private AnimalDataStore Store => _stores.Animal;

    public void Dispose() => _stores.Dispose();

    private static DateTime At(int second) => new DateTime(2026, 11, 4, 10, 0, 0, DateTimeKind.Utc).AddSeconds(second);

    private static EventIdentity Ev(int second, long index = 0) => new(At(second), second * 100 + index);

    private static ApiReachStatus Status(int presented, int consumed, int reaches, int successful) => new()
    {
        PelletsPresented = presented,
        PelletsConsumed = consumed,
        Reaches = reaches,
        SuccessfulReaches = successful
    };

    private static ApiAnimalStatus Animal(string name, double x = 1) =>
        new() { Identifier = "m", Name = name, DcsSendX = x, DcsSendY = 2, DcsSendZ = 3 };

    private static ReachEvent Reach(int init, double delay = 0.5) => new()
    {
        Init = init, End = init + 1, Max = init, Method = ReachEventMethod.RightHand,
        Outcome = ReachEventOutcome.Eaten, DelaySincePresented = delay
    };

    private static IntertrialResponse Response(int food = 1, List<ReachEvent>? reaches = null,
        List<ReachEvent>? hand = null) => new()
        {
            RhMaxVpList = [[1, 2, 3], null],
            ReachEvents = reaches ?? [Reach(1)],
            HandEvents = hand ?? [Reach(2)],
            OtherEvents = [],
            FoodConsumed = food,
            SuccessfulReaches = 1,
            TotalReaches = 1
        };

    private Task<WriteResult> Clamp(ApiEventKind kind, EventIdentity evt, string? session = SessionA,
        EventIdentity? key = null, bool known = true, double? intensity = null, double? frequency = null,
        AnimalDataStore? store = null) =>
        (store ?? Store).ApplyAutoClampEventAsync("m", kind, new AutoClampEventValues(session, evt)
        {
            Attempt = key, SessionKnown = known, Intensity = intensity, Frequency = frequency
        });

    private Task<WriteResult> Count(ReachCountScope scope, ReachCountField field, int count, DateOnly? day,
        EventIdentity evt, AnimalDataStore? store = null) =>
        (store ?? Store).ApplyReachCountChangeAsync("m", scope, field, count, day, evt);

    private async Task<List<Entities.AutoClampAttempt>> Attempts()
    {
        await using var db = _stores.AnimalDb("m");
        return await db.AutoClampAttempts.IgnoreQueryFilters().Include(a => a.Session).OrderBy(a => a.Id).ToListAsync();
    }

    private async Task<List<(int P, int C, int R, int S, DateOnly? Day)>> DayRows(TestStores? stores = null)
    {
        await using var db = (stores ?? _stores).AnimalDb("m");
        return (await db.ReachStatusDays.OrderBy(r => r.OccurredAt).ThenBy(r => r.EventIndex).ToListAsync())
            .Select(r => (r.PelletsPresented, r.PelletsConsumed, r.Reaches, r.SuccessfulReaches, r.Day)).ToList();
    }

    private async Task<List<(int P, int C, int R, int S)>> TotalRows(TestStores? stores = null)
    {
        await using var db = (stores ?? _stores).AnimalDb("m");
        return (await db.ReachStatusTotals.OrderBy(r => r.OccurredAt).ThenBy(r => r.EventIndex).ToListAsync())
            .Select(r => (r.PelletsPresented, r.PelletsConsumed, r.Reaches, r.SuccessfulReaches)).ToList();
    }

    // --- Repeats and conflicts --------------------------------------------------------------------------

    [Fact]
    public async Task Repeats_LeaveOneRow_AndReturnOk()
    {
        for (var i = 0; i < 2; i++)
        {
            Assert.Null((await Store.AddAnimalHistoryAsync(Animal("Pip"), Ev(1))).Conflict);
            Assert.Null((await Store.AddReachStatusIfChangedAsync("m", Status(1, 1, 1, 1), Status(1, 1, 1, 1),
                new DateOnly(2026, 11, 4), Ev(2))).Conflict);
            Assert.Null((await Count(ReachCountScope.Total, ReachCountField.Reaches, 5, null, Ev(3))).Conflict);
            Assert.Null((await Clamp(ApiEventKind.AutoClampEngaged, Ev(4), intensity: 100)).Conflict);
            Assert.Null((await Store.ReplaceIntertrialResultAsync("m", SessionA, 1, BatchA, Response(), Ev(5)))
                .Conflict);
        }

        await using var db = _stores.AnimalDb("m");
        Assert.Single(await db.AnimalHistory.ToListAsync());
        Assert.Equal(2, await db.ReachStatusTotals.CountAsync());
        Assert.Single(await db.ReachStatusDays.ToListAsync());
        Assert.Single(await db.AutoClampAttempts.ToListAsync());
        Assert.Single(await db.IntertrialResults.ToListAsync());
    }

    [Fact]
    public async Task ContentConflicts_ChangeNothing_AndNameTheDifference()
    {
        await Store.AddAnimalHistoryAsync(Animal("Pip"), Ev(1));
        var history = await Store.AddAnimalHistoryAsync(Animal("Pop"), Ev(1));
        Assert.Contains("AnimalHistory", history.Conflict);
        Assert.Contains("Name", history.Conflict);
        Assert.Contains("'Pip'", history.Conflict);
        Assert.Contains("'Pop'", history.Conflict);

        await Store.AddReachStatusIfChangedAsync("m", Status(1, 1, 1, 1), Status(1, 1, 1, 1), null, Ev(2));
        var snapshot = await Store.AddReachStatusIfChangedAsync("m", Status(1, 2, 1, 1), Status(1, 1, 1, 1), null,
            Ev(2));
        Assert.Contains("ReachStatusTotal", snapshot.Conflict);
        Assert.Contains("PelletsConsumed", snapshot.Conflict);

        await Count(ReachCountScope.Total, ReachCountField.Reaches, 7, null, Ev(3));
        var change = await Count(ReachCountScope.Total, ReachCountField.Reaches, 8, null, Ev(3));
        Assert.Contains("Reaches", change.Conflict);

        await Clamp(ApiEventKind.AutoClampEngaged, Ev(4), intensity: 100);
        var clamp = await Clamp(ApiEventKind.AutoClampEngaged, Ev(4), intensity: 90);
        Assert.Contains("EngagedIntensity", clamp.Conflict);

        await Store.ReplaceIntertrialResultAsync("m", SessionA, 1, BatchA, Response(food: 1), Ev(5));
        var result = await Store.ReplaceIntertrialResultAsync("m", SessionA, 1, BatchA, Response(food: 2), Ev(5));
        Assert.Contains("FoodConsumed", result.Conflict);

        await Store.ApplyTrialEventAsync("m", ApiEventKind.TrialStarted,
            new TrialEventValues(SessionA, 2, null, At(6)) { Reason = "a" });
        var trial = await Store.ApplyTrialEventAsync("m", ApiEventKind.TrialStarted,
            new TrialEventValues(SessionA, 2, null, At(6)) { Reason = "b" });
        Assert.Contains("Reason", trial.Conflict);

        await using var db = _stores.AnimalDb("m");
        Assert.Equal("Pip", (await db.AnimalHistory.SingleAsync()).Name);
        Assert.Equal(1, (await db.ReachStatusTotals.OrderBy(r => r.Id).FirstAsync()).PelletsConsumed);
        Assert.Equal(7, (await db.ReachStatusTotals.SingleAsync(r => r.EventIndex == Ev(3).EventIndex)).Reaches);
        Assert.Equal(100, (await db.AutoClampAttempts.SingleAsync()).EngagedIntensity);
        Assert.Equal(1, (await db.IntertrialResults.SingleAsync()).FoodConsumed);
        Assert.Equal("a", (await db.Trials.SingleAsync(t => t.Identifier == 2)).Reason);
    }

    [Fact]
    public async Task CountChange_DifferingOnlyInCarriedForwardColumns_IsNotAConflict()
    {
        await Count(ReachCountScope.Total, ReachCountField.Reaches, 5, null, Ev(5));
        // A missed earlier snapshot repairs the carried-forward columns of the count change after it.
        await Store.AddReachStatusIfChangedAsync("m", Status(3, 2, 1, 1), Status(0, 0, 0, 0), null, Ev(1));

        Assert.Null((await Count(ReachCountScope.Total, ReachCountField.Reaches, 5, null, Ev(5))).Conflict);
        Assert.Equal([(3, 2, 1, 1), (3, 2, 5, 1)], await TotalRows());
    }

    // --- Auto-clamp ---------------------------------------------------------------------------------------

    [Theory]
    [InlineData(ApiEventKind.AutoClampPlayReleaseTone)]
    [InlineData(ApiEventKind.AutoClampPreDisengage)]
    [InlineData(ApiEventKind.AutoClampDisengaged)]
    public async Task PartialAttempt_IsMergedIntoTheKeyedAttempt_AndSoftDeleted(ApiEventKind closing)
    {
        // Live missed the Engaged and built a partial attempt from this closing event.
        await Clamp(closing, Ev(2), intensity: 20, frequency: 440);
        await Clamp(ApiEventKind.AutoClampDisengaged, Ev(3), intensity: 63);

        // The load replays the attempt from its Engaged.
        await Clamp(ApiEventKind.AutoClampEngaged, Ev(1), intensity: 100);
        await Clamp(closing, Ev(2), key: Ev(1), intensity: 20, frequency: 440);
        await Clamp(ApiEventKind.AutoClampDisengaged, Ev(3), key: Ev(1), intensity: 63);

        var attempts = await Attempts();
        var live = Assert.Single(attempts, a => a.DeletedAt is null);
        Assert.Equal(At(1), live.EngagedAt);
        Assert.Equal(At(3), live.DisengagedAt);
        Assert.Equal(Ev(1).EventIndex, live.EventIndex);
        Assert.Single(attempts, a => a.DeletedAt is not null && a.EventIndex == Ev(2).EventIndex);

        // A repeat changes nothing.
        await Clamp(ApiEventKind.AutoClampEngaged, Ev(1), intensity: 100);
        await Clamp(closing, Ev(2), key: Ev(1), intensity: 20, frequency: 440);
        Assert.Equal(attempts.Count, (await Attempts()).Count);
    }

    [Fact]
    public async Task PartialMerge_ColumnHeldByBoth_IsAConflict_AndTheKeyedValueStays()
    {
        await Clamp(ApiEventKind.AutoClampPlayReleaseTone, Ev(5), frequency: 1);   // live partial
        await Clamp(ApiEventKind.AutoClampEngaged, Ev(1), intensity: 100);
        await Clamp(ApiEventKind.AutoClampPlayReleaseTone, Ev(3), key: Ev(1), frequency: 2);

        var result = await Clamp(ApiEventKind.AutoClampPlayReleaseTone, Ev(5), key: Ev(1), frequency: 1);

        Assert.Contains("ReleaseTone", result.Conflict);
        var keyed = Assert.Single(await Attempts(), a => a.DeletedAt is null);
        Assert.Equal(At(3), keyed.ReleaseTonePlayedAt);
        Assert.Equal(2, keyed.ReleaseToneFrequency);
    }

    [Fact]
    public async Task AttemptSession_FollowsAKnownContext_IncludingNoSession()
    {
        await Clamp(ApiEventKind.AutoClampEngaged, Ev(1), session: SessionA);

        await Clamp(ApiEventKind.AutoClampEngaged, Ev(1), session: SessionB);
        Assert.Equal(SessionB, Assert.Single(await Attempts()).Session?.Identifier);

        await Clamp(ApiEventKind.AutoClampEngaged, Ev(1), session: null, known: false);
        Assert.Equal(SessionB, Assert.Single(await Attempts()).Session?.Identifier);

        await Clamp(ApiEventKind.AutoClampEngaged, Ev(1), session: null, known: true);
        Assert.Null(Assert.Single(await Attempts()).SessionId);
    }

    [Fact]
    public async Task EngagedThenClosingEventsByKey_GiveOneCompleteAttempt()
    {
        await Clamp(ApiEventKind.AutoClampEngaged, Ev(1), intensity: 100);
        await Clamp(ApiEventKind.AutoClampPlayReleaseTone, Ev(2), key: Ev(1), frequency: 440);
        await Clamp(ApiEventKind.AutoClampPreDisengage, Ev(3), key: Ev(1), intensity: 20);
        await Clamp(ApiEventKind.AutoClampDisengaged, Ev(4), key: Ev(1), intensity: 63);

        var a = Assert.Single(await Attempts());
        Assert.Equal((At(1), At(2), At(3), At(4)), (a.EngagedAt, a.ReleaseTonePlayedAt, a.PreDisengagedAt, a.DisengagedAt));
    }

    [Fact]
    public async Task KeylessClosingEvents_BuildOnePartial_AndAReplayDoesNotDuplicateIt()
    {
        for (var i = 0; i < 2; i++)
        {
            await Clamp(ApiEventKind.AutoClampPreDisengage, Ev(2), intensity: 20);
            await Clamp(ApiEventKind.AutoClampDisengaged, Ev(3), intensity: 63);
        }

        var a = Assert.Single(await Attempts());
        Assert.Null(a.EngagedAt);
        Assert.Equal(Ev(2).EventIndex, a.EventIndex);
        Assert.Equal((At(2), At(3)), (a.PreDisengagedAt, a.DisengagedAt));
    }

    [Fact]
    public async Task KeylessClosingEvent_TakesTheAttemptOpenAtItsPosition()
    {
        await Clamp(ApiEventKind.AutoClampEngaged, Ev(1));
        await Clamp(ApiEventKind.AutoClampDisengaged, Ev(3));
        await Clamp(ApiEventKind.AutoClampEngaged, Ev(10));   // a newer, still-open attempt

        // Between the first attempt's Engaged and Disengaged: the first attempt, not the newer one.
        await Clamp(ApiEventKind.AutoClampPreDisengage, Ev(2), intensity: 20);
        // After the first attempt disengaged and before the second engaged: neither; a partial of its own.
        await Clamp(ApiEventKind.AutoClampPreDisengage, Ev(5), intensity: 30);

        var attempts = await Attempts();
        Assert.Equal(At(2), attempts.Single(a => a.EventIndex == Ev(1).EventIndex).PreDisengagedAt);
        Assert.Null(attempts.Single(a => a.EventIndex == Ev(10).EventIndex).PreDisengagedAt);
        Assert.Equal(At(5), attempts.Single(a => a.EventIndex == Ev(5).EventIndex).PreDisengagedAt);
    }

    [Fact]
    public async Task KeylessClosingEvent_FindsThePartialItIdentifies_EvenUnderAnotherSession()
    {
        // Live had no session; the load knows it.
        await Clamp(ApiEventKind.AutoClampPreDisengage, Ev(2), session: null, intensity: 20);

        await Clamp(ApiEventKind.AutoClampPreDisengage, Ev(2), session: SessionA, intensity: 20);

        var a = Assert.Single(await Attempts());
        Assert.Equal(SessionA, a.Session?.Identifier);
    }

    [Fact]
    public async Task SoftDeletedAttempt_IsNotResurrected()
    {
        await Clamp(ApiEventKind.AutoClampEngaged, Ev(1));
        await using (var db = _stores.AnimalDb("m"))
        {
            db.Remove(await db.AutoClampAttempts.SingleAsync());
            await db.SaveChangesAsync();
        }

        await Clamp(ApiEventKind.AutoClampEngaged, Ev(1));
        await Clamp(ApiEventKind.AutoClampDisengaged, Ev(2), key: Ev(1));

        var a = Assert.Single(await Attempts());
        Assert.NotNull(a.DeletedAt);
        Assert.Null(a.DisengagedAt);
    }

    // --- Reach status -------------------------------------------------------------------------------------

    [Fact]
    public async Task CountChangeDay_FollowsTheEventsAttributionDay_AndTheTableIsRepaired()
    {
        var d1 = new DateOnly(2026, 11, 3);
        var d2 = new DateOnly(2026, 11, 4);

        // Live missed dayStarted: the new day's first count change went under the previous day.
        await Count(ReachCountScope.Day, ReachCountField.PelletsPresented, 1, d1, Ev(1));
        await Count(ReachCountScope.Day, ReachCountField.PelletsConsumed, 1, d1, Ev(2));
        await Count(ReachCountScope.Day, ReachCountField.Reaches, 3, d1, Ev(3));
        await Count(ReachCountScope.Day, ReachCountField.PelletsPresented, 2, d1, Ev(4));
        await Count(ReachCountScope.Day, ReachCountField.PelletsPresented, 1, d2, Ev(5));
        await Count(ReachCountScope.Day, ReachCountField.PelletsPresented, 2, d2, Ev(6));

        // The load knows the day: the event at 5 (and so also 6) is the new day's.
        await Count(ReachCountScope.Day, ReachCountField.PelletsPresented, 1, d2, Ev(5));

        Assert.Equal([(1, 0, 0, 0, d1), (1, 1, 0, 0, d1), (1, 1, 3, 0, d1), (2, 1, 3, 0, d1), (1, 0, 0, 0, d2),
            (2, 0, 0, 0, d2)], await DayRows());
    }

    [Fact]
    public async Task DayCorrection_RebuildsTheRowFromItsPredecessor_AndRepairsItsSuccessors()
    {
        var d1 = new DateOnly(2026, 11, 3);
        var d2 = new DateOnly(2026, 11, 4);
        (ReachCountField Field, int Count, EventIdentity Evt)[] newDay =
        [
            (ReachCountField.PelletsPresented, 1, Ev(2)),
            (ReachCountField.PelletsConsumed, 2, Ev(3)),
            (ReachCountField.Reaches, 1, Ev(4))
        ];

        // Live missed dayStarted: the new day's changes went under the previous day, carrying its counts forward.
        await Store.AddReachStatusIfChangedAsync("m", Status(0, 0, 0, 0), Status(5, 1, 3, 0), d1, Ev(1));
        foreach (var (field, count, evt) in newDay)
            await Count(ReachCountScope.Day, field, count, d1, evt);
        Assert.Equal((1, 1, 3, 0, (DateOnly?)d1), (await DayRows())[1]);

        // The load replays the day with the new day as their attribution.
        foreach (var (field, count, evt) in newDay)
            await Count(ReachCountScope.Day, field, count, d2, evt);

        using var expected = new TestStores();
        await expected.Animal.AddReachStatusIfChangedAsync("m", Status(0, 0, 0, 0), Status(5, 1, 3, 0), d1, Ev(1));
        foreach (var (field, count, evt) in newDay)
            await Count(ReachCountScope.Day, field, count, d2, evt, expected.Animal);

        var rows = await DayRows();
        Assert.Equal((1, 0, 0, 0, (DateOnly?)d2), rows[1]);
        Assert.Equal(await DayRows(expected), rows);
    }

    [Fact]
    public async Task OlderEvent_IsComputedAgainstItsPredecessor_AndRepairsTheTotals()
    {
        await Store.AddReachStatusIfChangedAsync("m", Status(10, 3, 0, 0), Status(0, 0, 0, 0), null, Ev(1));
        await Count(ReachCountScope.Total, ReachCountField.PelletsPresented, 11, null, Ev(3));
        await Count(ReachCountScope.Total, ReachCountField.PelletsPresented, 12, null, Ev(5));

        // Missed live, loaded later: consumed=4 between the two presented changes.
        await Count(ReachCountScope.Total, ReachCountField.PelletsConsumed, 4, null, Ev(4));

        Assert.Equal([(10, 3, 0, 0), (11, 3, 0, 0), (11, 4, 0, 0), (12, 4, 0, 0)], await TotalRows());

        // The next live change builds on the repaired newest row.
        await Count(ReachCountScope.Total, ReachCountField.Reaches, 1, null, Ev(6));
        Assert.Equal((12, 4, 1, 0), (await TotalRows())[^1]);

        var reader = await Store.GetReachStatusAsync("m", null);
        Assert.Equal(4, reader.Total!.PelletsConsumed);
    }

    [Fact]
    public async Task UnchangedOlderEvent_WritesNothing()
    {
        await Count(ReachCountScope.Total, ReachCountField.Reaches, 1, null, Ev(1));
        await Count(ReachCountScope.Total, ReachCountField.Reaches, 2, null, Ev(5));

        await Count(ReachCountScope.Total, ReachCountField.Reaches, 1, null, Ev(3));

        Assert.Equal(2, (await TotalRows()).Count);
    }

    [Fact]
    public async Task Repair_StopsAtAFullSnapshot()
    {
        await Count(ReachCountScope.Total, ReachCountField.Reaches, 1, null, Ev(1));
        await Store.AddReachStatusIfChangedAsync("m", Status(0, 0, 9, 0), Status(0, 0, 0, 0), null, Ev(5));
        await Count(ReachCountScope.Total, ReachCountField.Reaches, 10, null, Ev(6));

        await Count(ReachCountScope.Total, ReachCountField.PelletsPresented, 7, null, Ev(3));

        Assert.Equal([(0, 0, 1, 0), (7, 0, 1, 0), (0, 0, 9, 0), (0, 0, 10, 0)], await TotalRows());
    }

    [Fact]
    public async Task HistoricalSnapshot_RepairsThePartialRowsAfterIt()
    {
        await Count(ReachCountScope.Total, ReachCountField.Reaches, 5, null, Ev(3));
        await Count(ReachCountScope.Total, ReachCountField.PelletsPresented, 2, null, Ev(4));

        await Store.AddReachStatusIfChangedAsync("m", Status(1, 1, 4, 1), Status(0, 0, 0, 0), null, Ev(1));

        Assert.Equal([(1, 1, 4, 1), (1, 1, 5, 1), (2, 1, 5, 1)], await TotalRows());
    }

    [Fact]
    public async Task DayTable_RolloverRowRestartsFromZero_AndIsNotChangedByAnEarlierDaysInsert()
    {
        var d1 = new DateOnly(2026, 11, 3);
        var d2 = new DateOnly(2026, 11, 4);
        await Count(ReachCountScope.Day, ReachCountField.Reaches, 3, d1, Ev(1));
        await Count(ReachCountScope.Day, ReachCountField.Reaches, 1, d2, Ev(5));

        await Count(ReachCountScope.Day, ReachCountField.PelletsPresented, 4, d1, Ev(3));

        Assert.Equal([(0, 0, 3, 0, d1), (4, 0, 3, 0, d1), (0, 0, 1, 0, d2)], await DayRows());
    }

    [Fact]
    public async Task Repair_OverManyRows_EqualsChronologicalIngestion()
    {
        var day = new DateOnly(2026, 11, 4);
        var events = Enumerable.Range(1, 250)
            .Select(i => (Field: (ReachCountField)(i % 4), Count: i, Evt: Ev(i * 2)))
            .ToList();
        var missed = events[3];

        foreach (var e in events.Where(e => e != missed))
            await Count(ReachCountScope.Day, e.Field, e.Count, day, e.Evt);
        await Count(ReachCountScope.Day, missed.Field, missed.Count, day, missed.Evt);

        using var expected = new TestStores();
        foreach (var e in events)
            await Count(ReachCountScope.Day, e.Field, e.Count, day, e.Evt, expected.Animal);

        Assert.Equal(await DayRows(expected), await DayRows());
    }

    // --- Sessions, trials, batches ------------------------------------------------------------------------

    [Fact]
    public async Task FirstEventAt_IsTheEarliestReferencingEvent_EvenWhenAppliedLast()
    {
        await Store.ApplySessionStartedAsync("m", SessionA, At(10), isAnalysisDeferred: true);
        await Store.ApplyTrialEventAsync("m", ApiEventKind.TrialStarted, new TrialEventValues(SessionA, 1, null, At(12)));
        await Store.ApplyBatchAnalysisStartedAsync("m", SessionA, BatchA, At(15), 1);
        await Clamp(ApiEventKind.AutoClampEngaged, Ev(5));

        await using var db = _stores.AnimalDb("m");
        Assert.Equal(At(5), (await db.Sessions.SingleAsync()).FirstEventAt);
    }

    [Fact]
    public async Task SeenColumns_AreEarliestWins()
    {
        await Store.ApplyTrialEventAsync("m", ApiEventKind.TrialPelletSeen, new TrialEventValues(SessionA, 1, null, At(5)));
        await Store.ApplyTrialEventAsync("m", ApiEventKind.TrialPelletSeen, new TrialEventValues(SessionA, 1, null, At(3)));
        await Store.ApplyTrialEventAsync("m", ApiEventKind.TrialPelletSeen, new TrialEventValues(SessionA, 1, null, At(7)));

        await using var db = _stores.AnimalDb("m");
        Assert.Equal(At(3), (await db.Trials.SingleAsync()).PelletSeenAt);
    }

    [Fact]
    public async Task KeyedRows_EqualTimeWithDifferentContent_IsAConflict_AndOlderIsIgnored()
    {
        await Store.ApplyTrialEventAsync("m", ApiEventKind.TrialEnded,
            new TrialEventValues(SessionA, 1, null, At(5)) { Result = "success" });
        Assert.NotNull((await Store.ApplyTrialEventAsync("m", ApiEventKind.TrialEnded,
            new TrialEventValues(SessionA, 1, null, At(5)) { Result = "failure" })).Conflict);
        Assert.Null((await Store.ApplyTrialEventAsync("m", ApiEventKind.TrialEnded,
            new TrialEventValues(SessionA, 1, null, At(4)) { Result = "failure" })).Conflict);

        await Store.ApplyTrialEventAsync("m", ApiEventKind.IntertrialSegmentationSave,
            new TrialEventValues(SessionA, 1, BatchA, At(6)) { Location = "/a" });
        Assert.NotNull((await Store.ApplyTrialEventAsync("m", ApiEventKind.IntertrialSegmentationSave,
            new TrialEventValues(SessionA, 1, BatchA, At(6)) { Location = "/b" })).Conflict);

        await Store.ApplyBatchAnalysisStartedAsync("m", SessionA, BatchA, At(7), 3);
        Assert.NotNull((await Store.ApplyBatchAnalysisStartedAsync("m", SessionA, BatchA, At(7), 4)).Conflict);

        await Store.ApplySessionStartedAsync("m", SessionA, At(1), isAnalysisDeferred: true);
        Assert.NotNull((await Store.ApplySessionStartedAsync("m", SessionA, At(1), isAnalysisDeferred: false)).Conflict);

        await using var db = _stores.AnimalDb("m");
        var trial = await db.Trials.SingleAsync();
        Assert.Equal(("success", At(5), "/a"), (trial.Result, trial.EndedAt!.Value, trial.IntertrialSegmentationSaveLocation));
        Assert.Equal(3, (await db.BatchAnalyses.SingleAsync()).AnalysisTrialCount);
        Assert.True((await db.Sessions.SingleAsync()).IsAnalysisDeferred);
    }

    [Fact]
    public async Task KeyedRows_ReplayedOutOfOrder_KeepTheLaterValues()
    {
        await Store.ApplyBatchAnalysisEndedAsync("m", SessionA, BatchA, At(20), 5, 1);
        await Store.ApplyBatchAnalysisStartedAsync("m", SessionA, BatchA, At(10), 2);

        await Store.ApplyTrialEventAsync("m", ApiEventKind.IntertrialSegmentationError,
            new TrialEventValues(SessionA, 1, BatchB, At(15)) { Error = "late" });
        await Store.ApplyTrialEventAsync("m", ApiEventKind.IntertrialSegmentationError,
            new TrialEventValues(SessionA, 1, BatchA, At(12)) { Error = "early" });
        await Store.ApplyTrialEventAsync("m", ApiEventKind.IntertrialPelletShift,
            new TrialEventValues(SessionA, 1, BatchB, At(16)) { PelletShiftJson = "{\"late\":1}" });
        await Store.ApplyTrialEventAsync("m", ApiEventKind.IntertrialPelletShift,
            new TrialEventValues(SessionA, 1, BatchA, At(13)) { PelletShiftJson = "{\"early\":1}" });
        await Store.ApplyTrialEventAsync("m", ApiEventKind.TrialEnded,
            new TrialEventValues(SessionA, 1, null, At(18)) { Result = "success" });
        await Store.ApplyTrialEventAsync("m", ApiEventKind.TrialEnded,
            new TrialEventValues(SessionA, 1, null, At(11)) { Result = "failure" });

        DateTime updatedAt;
        await using (var db = _stores.AnimalDb("m"))
        {
            var batch = await db.BatchAnalyses.SingleAsync(b => b.Identifier == BatchA);
            Assert.Equal((5, At(10)), (batch.AnalysisTrialCount!.Value, batch.StartedAt!.Value));

            var trial = await db.Trials.Include(t => t.BatchAnalysis).SingleAsync();
            Assert.Equal(("late", At(15)), (trial.IntertrialSegmentationError, trial.IntertrialSegmentationErrorAt!.Value));
            Assert.Equal("{\"late\":1}", trial.IntertrialPelletShift);
            Assert.Equal(BatchB, trial.BatchAnalysis!.Identifier);
            Assert.Equal(At(16), trial.BatchAnalysisAssignedAt);
            Assert.Equal("success", trial.Result);
            updatedAt = trial.UpdatedAt;
        }

        // Replaying an event already applied leaves UpdatedAt alone.
        await Store.ApplyTrialEventAsync("m", ApiEventKind.TrialEnded,
            new TrialEventValues(SessionA, 1, null, At(18)) { Result = "success" });
        await using (var db = _stores.AnimalDb("m"))
            Assert.Equal(updatedAt, (await db.Trials.SingleAsync()).UpdatedAt);
    }

    // --- Intertrial results -------------------------------------------------------------------------------

    [Fact]
    public async Task IntertrialResult_SameIdentityAndContent_WritesNothing()
    {
        await Store.ReplaceIntertrialResultAsync("m", SessionA, 1, BatchA, Response(), Ev(5));
        List<int> childIds;
        DateTime updatedAt;
        await using (var db = _stores.AnimalDb("m"))
        {
            childIds = await db.RawReachEvents.Select(r => r.Id).ToListAsync();
            updatedAt = (await db.IntertrialResults.SingleAsync()).UpdatedAt;
        }

        Assert.Null((await Store.ReplaceIntertrialResultAsync("m", SessionA, 1, BatchA, Response(), Ev(5))).Conflict);

        await using var after = _stores.AnimalDb("m");
        Assert.Equal(childIds, await after.RawReachEvents.Select(r => r.Id).ToListAsync());
        Assert.Equal(updatedAt, (await after.IntertrialResults.SingleAsync()).UpdatedAt);
    }

    [Fact]
    public async Task IntertrialResult_SameIdentityWithDifferentChildren_IsAConflict()
    {
        await Store.ReplaceIntertrialResultAsync("m", SessionA, 1, BatchA, Response(), Ev(5));

        var extraHand = await Store.ReplaceIntertrialResultAsync("m", SessionA, 1, BatchA,
            Response(hand: [Reach(2), Reach(3)]), Ev(5));
        Assert.Contains("HandReachEvents.Count", extraHand.Conflict);

        var delay = await Store.ReplaceIntertrialResultAsync("m", SessionA, 1, BatchA,
            Response(reaches: [Reach(1, delay: 0.75)]), Ev(5));
        Assert.Contains("DelaySincePresented", delay.Conflict);

        await using var db = _stores.AnimalDb("m");
        Assert.Single(await db.HandReachEvents.ToListAsync());
        Assert.Equal(0.5, (await db.RawReachEvents.SingleAsync()).DelaySincePresented);
    }

    [Fact]
    public async Task IntertrialResult_OlderDoesNotReplaceNewer_NewerReplacesAndStampsChildren()
    {
        await Store.ReplaceIntertrialResultAsync("m", SessionA, 1, BatchA, Response(food: 2), Ev(10));
        await Store.ReplaceIntertrialResultAsync("m", SessionA, 1, BatchA, Response(food: 1), Ev(5));

        await using (var db = _stores.AnimalDb("m"))
            Assert.Equal(2, (await db.IntertrialResults.SingleAsync()).FoodConsumed);

        await Store.ReplaceIntertrialResultAsync("m", SessionA, 1, BatchA, Response(food: 3), Ev(20));

        await using var after = _stores.AnimalDb("m");
        var result = await after.IntertrialResults.SingleAsync();
        Assert.Equal((3, At(20)), (result.FoodConsumed, result.OccurredAt));
        Assert.All(await after.RawReachEvents.ToListAsync(), r => Assert.Equal(At(20), r.OccurredAt));
        Assert.All(await after.HandReachEvents.ToListAsync(), r => Assert.Equal(At(20), r.OccurredAt));
    }

    // --- Registry name ------------------------------------------------------------------------------------

    private async Task<Entities.Animal> Registry()
    {
        await using var db = _stores.DeviceDb();
        return await db.Animals.IgnoreQueryFilters().SingleAsync(a => a.Identifier == "m");
    }

    [Fact]
    public async Task RegistryName_IsTheLatestHistoryRowsName()
    {
        await Store.AddAnimalHistoryAsync(Animal("New"), Ev(10));
        await Store.AddAnimalHistoryAsync(Animal("Old"), Ev(5));   // a replayed older rename
        Assert.Equal("New", (await Registry()).Name);

        // An older rename between two identical live names does not win either.
        await Store.AddAnimalHistoryAsync(Animal("New"), Ev(20));
        await Store.AddAnimalHistoryAsync(Animal("Between"), Ev(15));
        Assert.Equal("New", (await Registry()).Name);
        Assert.Equal(Ev(20).EventIndex, (await Registry()).NameEventIndex);
    }

    [Fact]
    public async Task RegistryName_ConflictingReplay_LeavesHistoryAndName()
    {
        await Store.AddAnimalHistoryAsync(Animal("Pip"), Ev(1));

        Assert.NotNull((await Store.AddAnimalHistoryAsync(Animal("Pip", x: 9), Ev(1))).Conflict);

        Assert.Equal("Pip", (await Registry()).Name);
        await using var db = _stores.AnimalDb("m");
        Assert.Equal(1, (await db.AnimalHistory.SingleAsync()).DcsSendX);
    }

    [Fact]
    public async Task RegistryName_IsRepairedByAReplay_WhenAnEarlierRunStoppedBetweenTheWrites()
    {
        await Store.AddAnimalHistoryAsync(Animal("Pip"), Ev(1));
        await using (var db = _stores.AnimalDb("m"))
        {
            db.AnimalHistory.Add(new Entities.AnimalHistory
            {
                Identifier = "m", Name = "Pop", OccurredAt = At(2), EventIndex = Ev(2).EventIndex
            });
            await db.SaveChangesAsync();
        }

        Assert.Equal("Pip", (await Registry()).Name);
        await Store.AddAnimalHistoryAsync(new ApiAnimalStatus { Identifier = "m", Name = "Pop" }, Ev(2));
        Assert.Equal("Pop", (await Registry()).Name);
    }

    [Fact]
    public async Task RegistryName_SoftDeletedRegistryRow_StaysDeleted()
    {
        await Store.AddAnimalHistoryAsync(Animal("Pip"), Ev(1));
        await using (var db = _stores.DeviceDb())
        {
            db.Remove(await db.Animals.SingleAsync());
            await db.SaveChangesAsync();
        }

        await Store.AddAnimalHistoryAsync(Animal("Pop"), Ev(2));
        await _stores.Device.SetAnimalNameAsync("m", "Other", Ev(3));

        var registry = await Registry();
        Assert.NotNull(registry.DeletedAt);
        Assert.Equal("Pip", registry.Name);
        await using var animal = _stores.AnimalDb("m");
        Assert.Equal(2, await animal.AnimalHistory.CountAsync());
    }

    // --- Event order on equal times -----------------------------------------------------------------------

    [Fact]
    public async Task EqualTimes_AreOrderedByEventIndex()
    {
        var lower = new EventIdentity(At(1), 10);
        var higher = new EventIdentity(At(1), 20);

        await Store.AddAnimalHistoryAsync(Animal("Higher"), higher);
        await Store.AddAnimalHistoryAsync(Animal("Lower"), lower);
        Assert.Equal("Higher", (await Registry()).Name);

        await Store.ReplaceIntertrialResultAsync("m", SessionA, 1, BatchA, Response(food: 2), higher);
        await Store.ReplaceIntertrialResultAsync("m", SessionA, 1, BatchA, Response(food: 1), lower);

        await Count(ReachCountScope.Total, ReachCountField.Reaches, 2, null, higher);
        await Count(ReachCountScope.Total, ReachCountField.PelletsPresented, 1, null, lower);

        await Clamp(ApiEventKind.AutoClampEngaged, lower);
        await Clamp(ApiEventKind.AutoClampPreDisengage, higher, intensity: 20);

        await using var db = _stores.AnimalDb("m");
        Assert.Equal(2, (await db.IntertrialResults.SingleAsync()).FoodConsumed);
        Assert.Equal([(1, 0, 0, 0), (1, 0, 2, 0)], await TotalRows());
        Assert.Equal(At(1), Assert.Single(await Attempts()).PreDisengagedAt);
        Assert.Equal(2, (await Store.GetReachStatusAsync("m", null)).Total!.Reaches);
        Assert.Equal("Higher", (await Store.GetAnimalDetailAsync("m"))!.Name);
    }

    // --- Gate ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task FirstWriteForANewAnimal_OfEachKind_DoesNotDeadlockOnItsOwnGate()
    {
        var writes = new Func<AnimalDataStore, Task>[]
        {
            s => s.AddAnimalHistoryAsync(new ApiAnimalStatus { Identifier = "n1", Name = "x" }, Ev(1)),
            s => s.ApplySessionStartedAsync("n2", SessionA, At(1), false),
            s => s.ApplySessionEndedAsync("n3", SessionA, At(1), 0, 0, 0),
            s => s.ApplyBatchAnalysisStartedAsync("n4", SessionA, BatchA, At(1), 1),
            s => s.ApplyBatchAnalysisEndedAsync("n5", SessionA, BatchA, At(1), 1, 0),
            s => s.ApplyTrialEventAsync("n6", ApiEventKind.TrialStarted, new TrialEventValues(SessionA, 1, null, At(1))),
            s => s.ApplyAutoClampEventAsync("n7", ApiEventKind.AutoClampEngaged, new AutoClampEventValues(SessionA, Ev(1))),
            s => s.ReplaceIntertrialResultAsync("n8", SessionA, 1, null, Response(), Ev(1)),
            s => s.AddReachStatusIfChangedAsync("n9", Status(1, 1, 1, 1), Status(1, 1, 1, 1), null, Ev(1)),
            s => s.ApplyReachCountChangeAsync("n10", ReachCountScope.Total, ReachCountField.Reaches, 1, null, Ev(1))
        };

        foreach (var write in writes)
        {
            var task = write(Store);
            Assert.Same(task, await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(5))));
            await task;
        }
    }

    [Fact]
    public async Task ConcurrentWrites_OfOneIdentity_LeaveOneRow()
    {
        await Store.EnsureAnimalDatabaseAsync("m");

        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
        {
            await Store.AddAnimalHistoryAsync(Animal("Pip"), Ev(1));
            await Count(ReachCountScope.Total, ReachCountField.Reaches, 3, null, Ev(2));
            await Clamp(ApiEventKind.AutoClampEngaged, Ev(3));
        })));

        await using var db = _stores.AnimalDb("m");
        Assert.Single(await db.AnimalHistory.ToListAsync());
        Assert.Single(await db.ReachStatusTotals.ToListAsync());
        Assert.Single(await db.AutoClampAttempts.ToListAsync());
    }

    [Fact]
    public async Task ConcurrentLiveAndHistoricalWrites_EndAsChronologicalIngestion()
    {
        await Store.AddReachStatusIfChangedAsync("m", Status(10, 3, 0, 0), Status(0, 0, 0, 0), null, Ev(1));

        await Task.WhenAll(
            Task.Run(() => Count(ReachCountScope.Total, ReachCountField.PelletsPresented, 11, null, Ev(5))),
            Task.Run(() => Count(ReachCountScope.Total, ReachCountField.PelletsConsumed, 4, null, Ev(3))),
            Task.Run(() => Store.EnsureAnimalDatabaseAsync("m")));

        Assert.Equal([(10, 3, 0, 0), (10, 4, 0, 0), (11, 4, 0, 0)], await TotalRows());
    }
}
