using AutoTrainer.Api.ApiTypes;
using AutoTrainer.Api.Data;
using AutoTrainer.Api.Data.Stores;
using AutoTrainer.Api.Endpoints;
using Xunit;

namespace AutoTrainer.Api.Tests.Data.Stores;

// Rows written with event times days before now, so CreatedAt (now) and the event time disagree: every reader must
// window, order and report on the event time.
public class AnimalDataStoreEventTimeReaderTests : IDisposable
{
    private const string SessionA = "11111111-1111-4111-8111-111111111111";
    private const string SessionB = "22222222-2222-4222-8222-222222222222";

    private static readonly PageRequest Page = PageRequest.From(null, null);
    private static readonly DateTime Old = DateTime.UtcNow.AddDays(-10);

    private readonly TestStores _stores = new();

    public void Dispose() => _stores.Dispose();

    private AnimalDataStore Store => _stores.Animal;

    private static EventIdentity Ev(DateTime when, long index) => new(EventTime.RoundToMilliseconds(when), index);

    private static IntertrialResponse Response(int food) => new()
    {
        RhMaxVpList = [],
        ReachEvents = [new ReachEvent { Init = 1, Method = ReachEventMethod.RightHand, Outcome = ReachEventOutcome.Eaten }],
        HandEvents = [new ReachEvent { Init = 2, Method = ReachEventMethod.RightHand, Outcome = ReachEventOutcome.Eaten }],
        OtherEvents = [new ReachEvent { Init = 3, Method = ReachEventMethod.Other, Outcome = ReachEventOutcome.Eaten }],
        FoodConsumed = food
    };

    [Fact]
    public async Task SessionWindow_IsOnTheEarliestEventTime()
    {
        await Store.ApplySessionStartedAsync("m", SessionA, Old, isAnalysisDeferred: false);
        // A session first seen mid-stream, with no StartedAt.
        await Store.ApplyTrialEventAsync("m", ApiEventKind.TrialPelletPresented,
            new TrialEventValues(SessionB, 1, null, Old.AddDays(-1)));

        Assert.Equal(0, await Store.CountSessionsAsync("m", new SessionFilter(Old.AddHours(1))));
        Assert.Equal(1, await Store.CountSessionsAsync("m", new SessionFilter(Old.AddMinutes(-1))));
        Assert.Equal(2, await Store.CountSessionsAsync("m", new SessionFilter(Old.AddDays(-2))));
    }

    [Fact]
    public async Task ReachAndIntertrialReaders_UseTheEventTime()
    {
        await Store.ReplaceIntertrialResultAsync("m", SessionA, 1, null, Response(1), Ev(Old, 1));
        await Store.ReplaceIntertrialResultAsync("m", SessionA, 2, null, Response(2), Ev(Old.AddDays(-3), 2));

        var since = Old.AddDays(-1);
        var observed = EventTime.RoundToMilliseconds(Old);

        var raw = await Store.GetRawReachEventsAsync("m", since, [], [], Page);
        Assert.Equal(observed, Assert.Single(raw.Items).ObservedAt);
        Assert.Equal(1, await Store.CountRawReachEventsAsync("m", since, [], []));
        Assert.Equal(observed, Assert.Single((await Store.GetHandReachEventsAsync("m", since, [], [], Page)).Items).ObservedAt);
        Assert.Equal(1, await Store.CountHandReachEventsAsync("m", since, [], []));
        Assert.Equal(observed, Assert.Single((await Store.GetOtherReachEventsAsync("m", since, [], [], Page)).Items).ObservedAt);
        Assert.Equal(1, await Store.CountOtherReachEventsAsync("m", since, [], []));

        var results = await Store.GetIntertrialResultsAsync("m", since, Page);
        Assert.Equal(observed, Assert.Single(results.Items).ObservedAt);
        Assert.Equal(1, await Store.CountIntertrialResultsAsync("m", since));
    }

    [Fact]
    public async Task NewestReaders_PickTheLatestByEventTime_NotByInsertOrder()
    {
        var day = DateOnly.FromDateTime(Old);
        await Store.AddReachStatusIfChangedAsync("m", Status(5), Status(5), day, Ev(Old.AddHours(2), 2));
        // Inserted later, but an earlier event.
        await Store.AddReachStatusIfChangedAsync("m", Status(3), Status(3), day, Ev(Old.AddHours(1), 1));
        await Store.AddAnimalHistoryAsync(new ApiAnimalStatus { Identifier = "m", Name = "Newer" }, Ev(Old.AddHours(2), 3));
        await Store.AddAnimalHistoryAsync(new ApiAnimalStatus { Identifier = "m", Name = "Older" }, Ev(Old.AddHours(1), 4));

        var detail = await Store.GetAnimalDetailAsync("m");
        Assert.Equal("Newer", detail!.Name);
        Assert.Equal(5, detail.ReachStatusTotal!.PelletsPresented);
        Assert.Equal(5, detail.ReachStatusDay!.PelletsPresented);

        var status = await Store.GetReachStatusAsync("m", day);
        Assert.Equal(5, status.Total!.PelletsPresented);
        Assert.Equal(5, status.Day!.PelletsPresented);

        var five = await Store.LoadFiveDayReachStatusAsync("m", day);
        Assert.Equal(5, five.CurrentDayCounts.PelletsPresented);
    }

    private static ApiReachStatus Status(int presented) => new() { PelletsPresented = presented };
}
