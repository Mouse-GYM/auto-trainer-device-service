using AutoTrainer.Api.ApiTypes;
using AutoTrainer.Api.Data;
using AutoTrainer.Api.Recording;
using Xunit;

namespace AutoTrainer.Api.Tests.Recording;

public class RecordingContextTrackerTests
{
    private static readonly TimeZoneInfo Denver = TimeZoneInfo.FindSystemTimeZoneById("America/Denver");

    private static RecordingContextTracker New() => new(Denver);

    private static EventIdentity Ev(long index) => new(new DateTime(2026, 11, 4, 10, 0, 0, DateTimeKind.Utc), index);

    private static ApiSystemStatus Status(string? session = null, string? animal = null, string? dayPath = null,
        bool autoClamp = false) => new()
    {
        Project = new ApiProjectStatus { SessionId = session ?? "", DayPath = dayPath ?? "" },
        Animal = animal is null ? null : new ApiAnimalStatus { Identifier = animal },
        Behavior = new ApiBehaviorStatus { IsAutoClampEnabled = autoClamp }
    };

    [Fact]
    public void SessionIsSeededFromStatus_OnlyUntilALifecycleEvent_AndAgainAfterAReset()
    {
        var t = New();
        Assert.False(t.Snapshot().SessionKnown);

        t.Advance(ApiEventKind.SystemStatus, Status(session: "s1"), Ev(1));
        Assert.Equal(("s1", true), (t.Snapshot().SessionId, t.Snapshot().SessionKnown));

        t.Advance(ApiEventKind.SessionEnded, new ApiSessionEndedPayload { SessionId = "s1" }, Ev(2));
        Assert.Equal((null, true), (t.Snapshot().SessionId, t.Snapshot().SessionKnown));

        t.Advance(ApiEventKind.SystemStatus, Status(session: "s1"), Ev(3));
        Assert.Null(t.Snapshot().SessionId);

        t.ResetSessionLifecycle();
        t.Advance(ApiEventKind.SystemStatus, Status(session: "s2"), Ev(4));
        Assert.Equal("s2", t.Snapshot().SessionId);
    }

    [Fact]
    public void SessionEndedForAnotherSession_LeavesTheCurrentOne()
    {
        var t = New();
        t.Advance(ApiEventKind.SessionStarted, new ApiSessionStartedPayload { SessionId = "s1" }, Ev(1));
        t.Advance(ApiEventKind.SessionEnded, new ApiSessionEndedPayload { SessionId = "s0" }, Ev(2));

        Assert.Equal("s1", t.Snapshot().SessionId);
    }

    [Fact]
    public void AttributionDay_IsTheNewerOfDayPathAndDayStarted()
    {
        var t = New();
        t.Advance(ApiEventKind.SystemStatus, Status(dayPath: "/x/20261103/agx002"), Ev(1));
        Assert.Equal(new DateOnly(2026, 11, 3), t.Snapshot().AttributionDay);

        // 2026-11-04 00:00 in Denver (MST, UTC-7).
        t.Advance(ApiEventKind.DayStarted, new ApiDayStartedPayload { Date = 1793775600.0 }, Ev(2));
        Assert.Equal(new DateOnly(2026, 11, 4), t.Snapshot().AttributionDay);

        t.Advance(ApiEventKind.SystemStatus, Status(dayPath: "/x/20261103/agx002"), Ev(3));
        Assert.Equal(new DateOnly(2026, 11, 4), t.Snapshot().AttributionDay);
    }

    [Fact]
    public void AnimalSelection_FollowsSelectedAndUpdated_IgnoresBlank_AndClearsOnNull()
    {
        var t = New();
        t.Advance(ApiEventKind.AnimalSelected, new ApiAnimalStatus { Identifier = "a" }, Ev(1));
        Assert.Equal("a", t.Snapshot().AnimalIdentifier);

        t.Advance(ApiEventKind.AnimalUpdated, new ApiAnimalStatus { Identifier = "b" }, Ev(2));
        Assert.Equal("b", t.Snapshot().AnimalIdentifier);

        t.Advance(ApiEventKind.AnimalSelected, new ApiAnimalStatus { Identifier = " " }, Ev(3));
        Assert.Equal("b", t.Snapshot().AnimalIdentifier);

        t.Advance(ApiEventKind.AnimalSelected, null, Ev(4));
        Assert.Null(t.Snapshot().AnimalIdentifier);

        t.Advance(ApiEventKind.SystemStatus, Status(animal: "c"), Ev(5));
        Assert.Equal("c", t.Snapshot().AnimalIdentifier);
    }

    [Fact]
    public void OpenAttempt_IsScopedByAnimalAndSession()
    {
        var t = New();
        t.Advance(ApiEventKind.AnimalSelected, new ApiAnimalStatus { Identifier = "a" }, Ev(1));
        t.Advance(ApiEventKind.SessionStarted, new ApiSessionStartedPayload { SessionId = "s1" }, Ev(2));

        Assert.Equal(Ev(3), t.Advance(ApiEventKind.AutoClampEngaged, null, Ev(3)).CurrentAttempt);

        // Another animal cannot see it; returning restores it.
        Assert.Null(t.Advance(ApiEventKind.AnimalSelected, new ApiAnimalStatus { Identifier = "b" }, Ev(4)).CurrentAttempt);
        Assert.Equal(Ev(3), t.Advance(ApiEventKind.AnimalSelected, new ApiAnimalStatus { Identifier = "a" }, Ev(5))
            .CurrentAttempt);

        // The Disengaged snapshot still carries it; it is gone afterward.
        Assert.Equal(Ev(3), t.Advance(ApiEventKind.AutoClampDisengaged, null, Ev(6)).CurrentAttempt);
        Assert.Null(t.Snapshot().CurrentAttempt);

        // A second Engaged replaces it, and SessionEnded drops it.
        t.Advance(ApiEventKind.AutoClampEngaged, null, Ev(7));
        Assert.Equal(Ev(8), t.Advance(ApiEventKind.AutoClampEngaged, null, Ev(8)).CurrentAttempt);
        t.Advance(ApiEventKind.SessionEnded, new ApiSessionEndedPayload { SessionId = "s1" }, Ev(9));
        t.Advance(ApiEventKind.SessionStarted, new ApiSessionStartedPayload { SessionId = "s1" }, Ev(10));
        Assert.Null(t.Snapshot().CurrentAttempt);
    }

    // Each word is one event: a status reporting the setting, a change of it, the start or end of trial 1 or 2, or a
    // producer restart. The expected value is the context of the last event.
    [Theory]
    [InlineData("status:on start1 end1", true)]
    [InlineData("status:off start1 end1", false)]
    [InlineData("on start1 end1", true)]
    [InlineData("off start1 end1", false)]
    // Changed during the trial, either way, is enabled.
    [InlineData("status:off start1 on end1", true)]
    [InlineData("status:off start1 on off end1", true)]
    [InlineData("status:on start1 off end1", true)]
    [InlineData("status:off start1 status:on end1", true)]
    // Never learned, or learned only once the trial was running.
    [InlineData("start1 end1", null)]
    [InlineData("start1 off end1", null)]
    [InlineData("start1 status:off end1", null)]
    [InlineData("start1 on end1", true)]
    // The start was missed.
    [InlineData("status:on end1", true)]
    [InlineData("status:off end1", null)]
    // A restart can change the setting without an event; a trial already seen enabled stays enabled.
    [InlineData("status:off launched start1 end1", null)]
    [InlineData("status:on launched start1 end1", null)]
    [InlineData("status:off terminating start1 end1", null)]
    [InlineData("status:off start1 launched end1", null)]
    [InlineData("status:on start1 launched end1", true)]
    [InlineData("status:off launched status:on start1 end1", true)]
    // Nothing carries over from one trial to the next.
    [InlineData("status:on start1 end1 off start2 end2", false)]
    [InlineData("status:off start1 end1 on start2 end2", true)]
    [InlineData("status:on start1 off end1 end2", null)]
    // A trial interrupted by another is not judged on the other's state.
    [InlineData("status:off start1 start2 end1", null)]
    public void TrialAutoClampEnabled_FollowsTheSettingThroughTheTrial(string events, bool? expected)
    {
        var t = New();
        RecordingContext context = null!;
        var index = 0;

        foreach (var name in events.Split(' '))
        {
            (ApiEventKind Kind, object Payload) e = name switch
            {
                "status:on" => (ApiEventKind.SystemStatus, Status(autoClamp: true)),
                "status:off" => (ApiEventKind.SystemStatus, Status(autoClamp: false)),
                "on" => (ApiEventKind.AutoClampEnabledChanged, new ApiIsEnabledPayload { IsEnabled = true }),
                "off" => (ApiEventKind.AutoClampEnabledChanged, new ApiIsEnabledPayload { IsEnabled = false }),
                "launched" => (ApiEventKind.ApplicationLaunched, new ApiVersionPayload()),
                "terminating" => (ApiEventKind.ApplicationTerminating, new ApiReasonPayload()),
                "start1" or "start2" => (ApiEventKind.TrialStarted,
                    new ApiTrialStartedPayload { SessionId = "s1", TrialId = name[^1] - '0' }),
                "end1" or "end2" => (ApiEventKind.TrialCaptureEnded,
                    new ApiSessionTrialPayload { SessionId = "s1", TrialId = name[^1] - '0' }),
                _ => throw new ArgumentException(name)
            };
            context = t.Advance(e.Kind, e.Payload, Ev(++index));
        }

        Assert.Equal(expected, context.TrialAutoClampEnabled);
    }

    [Fact]
    public void ForgetAutoClampEnabled_LeavesTheStateUnknownUntilTheNextReport()
    {
        var t = New();
        t.Advance(ApiEventKind.SystemStatus, Status(autoClamp: true), Ev(1));
        t.ForgetAutoClampEnabled();
        Assert.Null(t.Advance(ApiEventKind.TrialStarted, new ApiTrialStartedPayload { SessionId = "s1", TrialId = 1 },
            Ev(2)).TrialAutoClampEnabled);

        t.Advance(ApiEventKind.SystemStatus, Status(autoClamp: true), Ev(3));
        Assert.True(t.Snapshot().TrialAutoClampEnabled);
    }
}
