using AutoTrainer.Api.ApiTypes;
using AutoTrainer.Api.EventFiles;
using AutoTrainer.Api.Recording;
using Xunit;

namespace AutoTrainer.Api.Tests.EventFiles;

public class SessionLedgerTests
{
    private const string Target = "/d/20261111/agx/20261111_agx_h23_events.csv";
    private const string Next0 = "/d/20261112/agx/20261112_agx_h00_events.csv";
    private const string Next1 = "/d/20261112/agx/20261112_agx_h01_events.csv";

    private static readonly RecordingContext NoSession = new("m", null, true, null, null, null);

    private static (ApiEventKind, object) Started(string s) =>
        (ApiEventKind.SessionStarted, new ApiSessionStartedPayload { SessionId = s });

    private static (ApiEventKind, object) Ended(string s) =>
        (ApiEventKind.SessionEnded, new ApiSessionEndedPayload { SessionId = s });

    private static (ApiEventKind, object) BatchStarted(string s, string b) =>
        (ApiEventKind.BatchAnalysisStarted, new ApiBatchAnalysisStartedPayload { SessionId = s, BatchId = b });

    private static (ApiEventKind, object) BatchEnded(string s, string b) =>
        (ApiEventKind.BatchAnalysisEnded, new ApiBatchAnalysisEndedPayload { SessionId = s, BatchId = b });

    private static SessionLedger Day(params (ApiEventKind Kind, object Payload)[] rows)
    {
        var ledger = new SessionLedger();
        var line = 2;
        foreach (var (kind, payload) in rows)
            ledger.Observe(kind, payload, Target, line++);
        ledger.EndTargetDay();
        return ledger;
    }

    [Fact]
    public void EndedOrSupersededSessions_AreLoaded()
    {
        var ledger = Day(Started("a"), Ended("a"), Started("b"), Started("c"));

        Assert.Equal(["a", "b"], ledger.Loaded.Order());
        Assert.Equal(["c"], ledger.OpenSessions);
    }

    [Fact]
    public void ASessionWithABatchOpenAtItsEnd_StaysOpenUntilTheBatchEnds()
    {
        Assert.Equal(["a"], Day(Started("a"), BatchStarted("a", "x"), Ended("a")).OpenSessions);
        Assert.Empty(Day(Started("a"), BatchStarted("a", "x"), Ended("a"), BatchEnded("a", "x")).OpenSessions);
    }

    [Theory]
    [InlineData("ended")]
    [InlineData("superseded")]
    [InlineData("batch")]
    public void ASessionOpenAtMidnight_ClosesInTheNextDay(string how)
    {
        var ledger = how == "batch"
            ? Day(Started("a"), BatchStarted("a", "x"), Ended("a"))
            : Day(Started("a"));

        var close = how switch
        {
            "ended" => Ended("a"),
            "superseded" => Started("b"),
            _ => BatchEnded("a", "x")
        };
        ledger.ObserveNextDay(close.Item1, close.Item2, Next1, 7);

        Assert.Empty(ledger.OpenSessions);
        Assert.Equal((Next1, 7), ledger.NextDayClose["a"]);
        Assert.Contains("a", ledger.Loaded);
        Assert.Empty(ledger.Unclosed);
    }

    [Fact]
    public void ASessionWithNoCloseInTheNextDay_IsUnclosedAndNotLoaded()
    {
        var ledger = Day(Started("a"), Ended("a"), Started("b"));

        Assert.Equal(["b"], ledger.Unclosed);
        Assert.DoesNotContain("b", ledger.Loaded);
    }

    [Fact]
    public void ShouldRecord_FollowsTheSessionScope()
    {
        var ledger = Day(Started("a"), Ended("a"), Started("b"));
        ledger.ObserveNextDay(ApiEventKind.SessionEnded, new ApiSessionEndedPayload { SessionId = "b" }, Next0, 5);
        var inB = NoSession with { SessionId = "b" };
        var trial = new ApiSessionTrialPayload { SessionId = "b", TrialId = 1 };

        // Target day: unparented rows always; session-parented rows of loaded sessions only.
        Assert.True(ledger.ShouldRecord(ApiEventKind.AlarmChanged, new ApiAlarmStatus(), NoSession, false, Target, 9));
        Assert.True(ledger.ShouldRecord(ApiEventKind.TrialPelletPresented, trial, NoSession, false, Target, 9));
        Assert.False(ledger.ShouldRecord(ApiEventKind.TrialPelletPresented,
            new ApiSessionTrialPayload { SessionId = "yesterday" }, NoSession, false, Target, 9));

        // Next day: nothing unparented; the peeked session only up to and including its close.
        Assert.False(ledger.ShouldRecord(ApiEventKind.AlarmChanged, new ApiAlarmStatus(), NoSession, true, Next0, 2));
        Assert.True(ledger.ShouldRecord(ApiEventKind.TrialPelletPresented, trial, NoSession, true, Next0, 5));
        Assert.False(ledger.ShouldRecord(ApiEventKind.TrialPelletPresented, trial, NoSession, true, Next0, 6));
        Assert.False(ledger.ShouldRecord(ApiEventKind.TrialPelletPresented, trial, NoSession, true, Next1, 1));

        // Auto-clamp rows take the context's session, and are unparented with none.
        Assert.True(ledger.ShouldRecord(ApiEventKind.AutoClampEngaged, null, inB, true, Next0, 3));
        Assert.True(ledger.ShouldRecord(ApiEventKind.AutoClampEngaged, null, NoSession, false, Target, 3));
        Assert.False(ledger.ShouldRecord(ApiEventKind.AutoClampEngaged, null, NoSession with { SessionId = "x" },
            false, Target, 3));
    }
}
