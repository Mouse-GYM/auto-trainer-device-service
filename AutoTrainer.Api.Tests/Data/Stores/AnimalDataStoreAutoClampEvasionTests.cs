using AutoTrainer.Api.ApiTypes;
using AutoTrainer.Api.Contracts;
using AutoTrainer.Api.Data.Entities;
using AutoTrainer.Api.Data.Stores;
using AutoTrainer.Api.Endpoints;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AutoTrainer.Api.Tests.Data.Stores;

// The evasion rule over stored rows: the trial's autoclamp state, which attempts reach into the trial, and what the
// filter, the session counts and the trial rows make of them.
public sealed class AnimalDataStoreAutoClampEvasionTests : IDisposable
{
    private const string Mouse = "m";
    private const string SessionA = "11111111-1111-4111-8111-111111111111";
    private const string SessionB = "22222222-2222-4222-8222-222222222222";
    private const string SessionC = "33333333-3333-4333-8333-333333333333";

    private static readonly SessionFilter Confirmed = new(AutoClampEvasion: AutoClampEvasion.Confirmed);
    private static readonly SessionFilter Undetermined = new(AutoClampEvasion: AutoClampEvasion.Undetermined);

    private readonly TestStores _stores = new();

    private AnimalDataStore Store => _stores.Animal;

    public void Dispose() => _stores.Dispose();

    private static DateTime At(int second) =>
        new DateTime(2026, 11, 4, 10, 0, 0, DateTimeKind.Utc).AddSeconds(second);

    private Task<WriteResult> TrialEvent(ApiEventKind kind, int second, bool? enabled, string session = SessionA,
        int trial = 1) => Store.ApplyTrialEventAsync(Mouse, kind,
        new TrialEventValues(session, trial, null, At(second)) { AutoClampEnabled = enabled });

    private Task<WriteResult> Result(int food, string session = SessionA, int trial = 1, int second = 1000) =>
        Store.ReplaceIntertrialResultAsync(Mouse, session, trial, null,
            new IntertrialResponse { FoodConsumed = food, TotalReaches = 1 }, TestEvents.Next(At(second)));

    // Runs from second 100 to second 110 unless told otherwise.
    private async Task Trial(string session = SessionA, int trial = 1, int? start = 100, int? end = 110,
        bool? enabled = true, int? food = 1)
    {
        if (start is { } s)
            await TrialEvent(ApiEventKind.TrialStarted, s, enabled, session, trial);
        if (end is { } e)
            await TrialEvent(ApiEventKind.TrialCaptureEnded, e, enabled, session, trial);
        if (food is { } f)
            await Result(f, session, trial);
    }

    private async Task Attempt(int? engaged = null, int? tone = null, int? preDisengage = null, int? disengaged = null,
        string? session = SessionA)
    {
        foreach (var (kind, second) in new[]
                 {
                     (ApiEventKind.AutoClampEngaged, engaged), (ApiEventKind.AutoClampPlayReleaseTone, tone),
                     (ApiEventKind.AutoClampPreDisengage, preDisengage), (ApiEventKind.AutoClampDisengaged, disengaged)
                 })
            if (second is { } s)
                await Store.ApplyAutoClampEventAsync(Mouse, kind,
                    new AutoClampEventValues(session, TestEvents.Next(At(s))));
    }

    private async Task<bool?> StoredState(string session = SessionA, int trial = 1)
    {
        await using var db = _stores.AnimalDb(Mouse);
        return (await db.Trials.SingleAsync(t => t.Session!.Identifier == session && t.Identifier == trial))
            .AutoClampEnabled;
    }

    private async Task<TrialDto> Row(string session = SessionA, int trial = 1) =>
        (await Store.GetTrialAsync(Mouse, session, trial, expandRightHandReaches: false))!;

    private static (bool?, bool, AutoClampEvasion?) Verdict(TrialDto t) =>
        (t.AutoClampEnabled, t.AutoClampEngaged, t.AutoClampEvasion);

    private async Task<string[]> Sessions(SessionFilter filter)
    {
        var list = await Store.GetSessionsAsync(Mouse, filter, PageRequest.From(1, 50));
        Assert.Equal(list.TotalCount, await Store.CountSessionsAsync(Mouse, filter));
        return [.. list.Items.Select(s => s.Identifier).Order()];
    }

    private async Task<SessionSummaryDto> Summary(string session = SessionA) =>
        (await Store.GetSessionsAsync(Mouse, default, PageRequest.From(1, 50))).Items.Single(s => s.Identifier == session);

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(false, false, false)]
    [InlineData(null, null, null)]
    // Off at the start says nothing about the rest of the trial.
    [InlineData(false, null, null)]
    [InlineData(true, null, true)]
    [InlineData(null, true, true)]
    public async Task State_ComesFromBothTrialEvents(bool? atStart, bool? atEnd, bool? expected)
    {
        await TrialEvent(ApiEventKind.TrialStarted, 100, atStart);
        await TrialEvent(ApiEventKind.TrialCaptureEnded, 110, atEnd);

        Assert.Equal(expected, await StoredState());
    }

    [Theory]
    [InlineData(null, false, false)]
    [InlineData(null, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, true)]
    [InlineData(true, null, true)]
    [InlineData(false, null, false)]
    public async Task Replay_FillsInAndCorrectsTheState_WithoutAConflict_AndNeverForgetsIt(bool? live, bool? loaded,
        bool? expected)
    {
        await Trial(enabled: live);

        Assert.Null((await TrialEvent(ApiEventKind.TrialStarted, 100, loaded)).Conflict);
        Assert.Null((await TrialEvent(ApiEventKind.TrialCaptureEnded, 110, loaded)).Conflict);

        Assert.Equal(expected, await StoredState());
    }

    [Fact]
    public async Task AnOlderTrialEvent_DoesNotChangeTheState()
    {
        await Trial(enabled: false);

        await TrialEvent(ApiEventKind.TrialStarted, 95, true);
        await TrialEvent(ApiEventKind.TrialCaptureEnded, 105, true);

        Assert.False(await StoredState());
    }

    // Trial: 100 to 110.
    [Theory]
    [InlineData(102, null, null, 105, true)]
    [InlineData(100, null, null, 105, true)]
    [InlineData(110, null, null, 115, true)]
    [InlineData(111, null, null, 115, false)]
    [InlineData(90, null, null, 99, false)]
    [InlineData(90, null, null, 100, true)]
    [InlineData(90, null, null, 105, true)]
    [InlineData(90, null, null, 120, true)]
    // No recorded disengage: engaged only as late as something recorded says so.
    [InlineData(105, null, null, null, true)]
    [InlineData(90, null, null, null, false)]
    [InlineData(90, 105, null, null, true)]
    [InlineData(90, null, 105, null, true)]
    [InlineData(90, 95, 96, null, false)]
    // The engage was missed.
    [InlineData(null, null, null, 105, true)]
    [InlineData(null, 105, null, null, true)]
    [InlineData(null, null, null, 99, false)]
    public async Task Engaged_IsAnAttemptReachingIntoTheTrial(int? engaged, int? tone, int? preDisengage,
        int? disengaged, bool expected)
    {
        await Trial();
        await Attempt(engaged, tone, preDisengage, disengaged);

        var row = await Row();
        Assert.Equal(expected, row.AutoClampEngaged);
        Assert.Equal(expected ? AutoClampEvasion.None : AutoClampEvasion.Confirmed, row.AutoClampEvasion);
        Assert.Equal(expected ? [] : new[] { SessionA }, await Sessions(Confirmed));
    }

    // The usual case in real data: finished attempts before the trial and later ones after it.
    [Fact]
    public async Task Engaged_IsJudgedOnTheAttemptNearestTheTrial()
    {
        await Trial(trial: 1, start: 100, end: 110);
        await Trial(trial: 2, start: 200, end: 210);
        await Attempt(engaged: 50, disengaged: 60);
        await Attempt(engaged: 102, disengaged: 105);
        await Attempt(engaged: 250, disengaged: 260);

        Assert.True((await Row(trial: 1)).AutoClampEngaged);
        Assert.False((await Row(trial: 2)).AutoClampEngaged);
    }

    // With one bound missing, the trial is the moment that was recorded.
    [Theory]
    [InlineData(100, null, 90, 105, true)]
    [InlineData(100, null, 102, 105, false)]
    [InlineData(null, 110, 105, 115, true)]
    [InlineData(null, 110, 102, 105, false)]
    [InlineData(null, null, 102, 105, false)]
    public async Task Engaged_WithABoundMissing_IsJudgedOnTheOtherOne(int? start, int? end, int engaged, int disengaged,
        bool expected)
    {
        await Trial(start: start, end: end);
        await Attempt(engaged, disengaged: disengaged);

        Assert.Equal(expected, (await Row()).AutoClampEngaged);
    }

    [Fact]
    public async Task Engaged_IsMatchedByTime_NotBySession_AndIgnoresDeletedAttempts()
    {
        await Trial();
        await Attempt(engaged: 102, disengaged: 105, session: null);
        Assert.True((await Row()).AutoClampEngaged);

        await using (var db = _stores.AnimalDb(Mouse))
        {
            db.AutoClampAttempts.Remove(await db.AutoClampAttempts.SingleAsync());
            await db.SaveChangesAsync();
        }

        Assert.False((await Row()).AutoClampEngaged);
    }

    [Theory]
    [InlineData(true, 1, AutoClampEvasion.Confirmed)]
    [InlineData(true, 3, AutoClampEvasion.Confirmed)]
    [InlineData(null, 1, AutoClampEvasion.Undetermined)]
    [InlineData(false, 1, AutoClampEvasion.None)]
    [InlineData(true, 0, AutoClampEvasion.None)]
    [InlineData(null, 0, AutoClampEvasion.None)]
    [InlineData(true, null, null)]
    public async Task Verdict_IsTheSameInTheFilterTheCountsAndTheRows(bool? enabled, int? food,
        AutoClampEvasion? expected)
    {
        await Trial(enabled: enabled, food: food);

        (bool?, bool, AutoClampEvasion?) verdict = (enabled, false, expected);
        Assert.Equal(verdict, Verdict(await Row()));
        Assert.Equal(expected == AutoClampEvasion.Confirmed ? [SessionA] : [], await Sessions(Confirmed));
        Assert.Equal(expected == AutoClampEvasion.Undetermined ? [SessionA] : [], await Sessions(Undetermined));

        int? confirmed = expected is null ? null : expected == AutoClampEvasion.Confirmed ? 1 : 0;
        int? undetermined = expected is null ? null : expected == AutoClampEvasion.Undetermined ? 1 : 0;
        var summary = await Summary();
        Assert.Equal((confirmed, undetermined), (summary.AutoClampEvasionCount, summary.AutoClampUndeterminedCount));

        var detail = (await Store.GetSessionAsync(Mouse, SessionA, new SessionExpand(true, false, false),
            SortRequest.From(null)))!;
        Assert.Equal((confirmed, undetermined), (detail.AutoClampEvasionCount, detail.AutoClampUndeterminedCount));
        Assert.Equal(verdict, Verdict(Assert.Single(detail.Trials!)));
        Assert.Equal(verdict, Verdict(Assert.Single((await Store.GetTrialsAsync(Mouse, SessionA, default,
            SortRequest.From(null), PageRequest.From(1, 50))).Items)));
    }

    [Fact]
    public async Task Session_CountsItsTrials_AndItsLinkedAttempts()
    {
        await Trial(trial: 1, start: 100, end: 110);
        await Trial(trial: 2, start: 200, end: 210);
        await Trial(trial: 3, start: 300, end: 310, enabled: null);
        await Trial(trial: 4, start: 400, end: 410);
        await Attempt(engaged: 402, disengaged: 405);
        await Trial(trial: 5, start: 500, end: 510, food: null);
        await Attempt(engaged: 602, disengaged: 605);
        await Attempt(engaged: 702, disengaged: 705, session: null);

        var summary = await Summary();

        Assert.Equal((2, 1, 2), (summary.AutoClampEvasionCount, summary.AutoClampUndeterminedCount,
            summary.AutoClampAttemptCount));
        Assert.Equal([SessionA], await Sessions(Confirmed));
        Assert.Equal([SessionA], await Sessions(Undetermined));
    }

    [Fact]
    public async Task Filter_CombinesWithTheTrialFlagsOnOneTrial()
    {
        // SessionA: the evasion and the sighting are on different trials. SessionB: on the same one.
        await Trial(SessionA, trial: 1, start: 100, end: 110);
        await TrialEvent(ApiEventKind.TrialPelletSeen, 201, null, SessionA, trial: 2);
        await Trial(SessionB, trial: 1, start: 300, end: 310);
        await TrialEvent(ApiEventKind.TrialPelletSeen, 301, null, SessionB, trial: 1);

        Assert.Equal([SessionA, SessionB], await Sessions(Confirmed));
        Assert.Equal([SessionB], await Sessions(Confirmed with { RequirePelletSeenTrial = true }));
    }

    [Fact]
    public async Task FilteredList_PagesNewestFirst()
    {
        foreach (var (session, second) in new[] { (SessionA, 100), (SessionB, 200), (SessionC, 300) })
        {
            await Store.ApplySessionStartedAsync(Mouse, session, At(second - 1), isAnalysisDeferred: false);
            await Trial(session, start: second, end: second + 10);
        }

        var first = await Store.GetSessionsAsync(Mouse, Confirmed, PageRequest.From(1, 2));
        var second2 = await Store.GetSessionsAsync(Mouse, Confirmed, PageRequest.From(2, 2));

        Assert.Equal((3, 3), (first.TotalCount, second2.TotalCount));
        Assert.Equal([SessionC, SessionB], first.Items.Select(s => s.Identifier));
        Assert.Equal([SessionA], second2.Items.Select(s => s.Identifier));
    }

    [Fact]
    public async Task Verdict_FollowsWhatArrivesLater()
    {
        await Trial(food: null);
        await Attempt(engaged: 90);
        Assert.Null((await Row()).AutoClampEvasion);

        await Result(food: 1);
        Assert.Equal(AutoClampEvasion.Confirmed, (await Row()).AutoClampEvasion);

        // The attempt begun before the trial turns out to have been engaged into it.
        await Attempt(disengaged: 105);
        Assert.Equal(AutoClampEvasion.None, (await Row()).AutoClampEvasion);
    }

    [Fact]
    public async Task SessionEnded_ReturnsTheSameSummaryAsTheList()
    {
        await Store.ApplySessionStartedAsync(Mouse, SessionA, At(99), isAnalysisDeferred: true);
        await Trial();
        await Attempt(engaged: 120, disengaged: 125);

        var (summary, conflict) = await Store.ApplySessionEndedAsync(Mouse, SessionA, At(900), 1, 1, 0);

        Assert.Null(conflict);
        Assert.Equal((1, 0, 1), (summary!.AutoClampEvasionCount, summary.AutoClampUndeterminedCount,
            summary.AutoClampAttemptCount));
        Assert.Equal(await Summary(), summary);
    }
}
