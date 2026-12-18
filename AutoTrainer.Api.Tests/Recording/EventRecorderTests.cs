using AutoTrainer.Api.ApiTypes;
using AutoTrainer.Api.Contracts;
using AutoTrainer.Api.Data;
using AutoTrainer.Api.Data.Stores;
using AutoTrainer.Api.Recording;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace AutoTrainer.Api.Tests.Recording;

public class EventRecorderTests
{
    private const string Session = "s1";

    private static readonly EventIdentity Id = new(new DateTime(2026, 11, 4, 10, 0, 0, DateTimeKind.Utc), 42);
    private static readonly DateOnly Day = new(2026, 11, 4);
    private static readonly EventIdentity Attempt = new(Id.OccurredAt.AddSeconds(-5), 41);

    private static readonly RecordingContext Context = new("mouse-1", Session, true, Day, Attempt, true);

    private readonly Mock<IAnimalDataStore> _animal = new();
    private readonly Mock<IDeviceDataStore> _device = new();

    private EventRecorder Recorder => new(_animal.Object, _device.Object, NullLogger<EventRecorder>.Instance);

    private Task<RecordResult> Record(ApiEventKind kind, object? payload, RecordingContext? context = null,
        CancellationToken ct = default) =>
        Recorder.RecordAsync(new RecordedEvent(kind, payload, Id), context ?? Context, ct);

    [Fact]
    public async Task Alarm_And_Detector_GoToTheDeviceStoreWithTheIdentity()
    {
        var alarm = new ApiAlarmStatus { AlarmId = ApiAlarmKind.AnimalMissing };
        var detector = new ApiDetectorStatus { DetectorId = ApiDetectorKind.FrontDoor };

        Assert.Equal(RecordOutcome.Recorded, (await Record(ApiEventKind.AlarmChanged, alarm)).Outcome);
        Assert.Equal(RecordOutcome.Recorded, (await Record(ApiEventKind.DetectorChanged, detector)).Outcome);

        _device.Verify(s => s.AddAlarmHistoryAsync(alarm, Id, It.IsAny<CancellationToken>()), Times.Once);
        _device.Verify(s => s.AddDetectorHistoryAsync(detector, Id, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Emergencies_SurfaceTheRowId_AndPassTheStamp()
    {
        var stop = new ApiEmergencyStopPayload { Reason = "user-button" };
        var sent = Id.OccurredAt.AddSeconds(1);
        _device.Setup(s => s.AddEmergencyStopAsync(stop, Id.OccurredAt, Id.EventIndex, sent, It.IsAny<CancellationToken>()))
            .ReturnsAsync(((int?)7, (string?)null));

        var result = await Recorder.RecordAsync(
            new RecordedEvent(ApiEventKind.EmergencyStop, stop, Id) { NotificationSentAt = sent }, Context);

        Assert.Equal((RecordOutcome.Recorded, 7), (result.Outcome, result.EmergencyRowId!.Value));
    }

    [Fact]
    public async Task EmergencyKindConflict_SurfacesNoRowId()
    {
        var resume = new ApiEmergencyResumePayload { Reason = "user-button" };
        _device.Setup(s => s.AddEmergencyResumeAsync(resume, Id.OccurredAt, Id.EventIndex, null,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(((int?)null, "EmergencyStopHistory: Kind differs"));

        var result = await Record(ApiEventKind.EmergencyResume, resume);

        Assert.Equal(RecordOutcome.Conflict, result.Outcome);
        Assert.Null(result.EmergencyRowId);
        Assert.Contains("Kind", result.Conflict);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [InlineData(null)]
    public async Task AutoClampState_IsRecordedOnTrialStartedAndTrialCaptureEnded_Only(bool? enabled)
    {
        var context = Context with { TrialAutoClampEnabled = enabled };
        var trial = new ApiSessionTrialPayload { SessionId = Session, TrialId = 3 };

        await Record(ApiEventKind.TrialStarted, new ApiTrialStartedPayload { SessionId = Session, TrialId = 3 },
            context);
        await Record(ApiEventKind.TrialCaptureEnded, trial, context);
        await Record(ApiEventKind.TrialPelletPresented, trial, context);
        await Record(ApiEventKind.TrialEnded, new ApiTrialEndedPayload { SessionId = Session, TrialId = 3 }, context);

        VerifyTrial(ApiEventKind.TrialStarted, enabled);
        VerifyTrial(ApiEventKind.TrialCaptureEnded, enabled);
        VerifyTrial(ApiEventKind.TrialPelletPresented, null);
        VerifyTrial(ApiEventKind.TrialEnded, null);

        void VerifyTrial(ApiEventKind kind, bool? expected) => _animal.Verify(s => s.ApplyTrialEventAsync("mouse-1",
            kind, It.Is<TrialEventValues>(v => v.AutoClampEnabled == expected), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task SessionEvents_GoToTheContextAnimal_AndSessionEndedSurfacesTheSummary()
    {
        var summary = new SessionSummaryDto(Session, null, null, true, 1, 1, 0, 0, 0, 0);
        _animal.Setup(s => s.ApplySessionEndedAsync("mouse-1", Session, Id.OccurredAt, 1, 1, 0,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((summary, (string?)null));

        await Record(ApiEventKind.SessionStarted, new ApiSessionStartedPayload { SessionId = Session, IsAnalysisDeferred = true });
        var ended = await Record(ApiEventKind.SessionEnded, new ApiSessionEndedPayload
        {
            SessionId = Session, CaptureTrialCount = 1, AnalysisTrialCount = 1, FailedTrialCount = 0
        });
        await Record(ApiEventKind.BatchAnalysisStarted,
            new ApiBatchAnalysisStartedPayload { SessionId = Session, BatchId = "b", AnalysisTrialCount = 2 });
        await Record(ApiEventKind.BatchAnalysisEnded,
            new ApiBatchAnalysisEndedPayload { SessionId = Session, BatchId = "b", AnalysisTrialCount = 2, FailedTrialCount = 1 });

        Assert.Same(summary, ended.SessionSummary);
        _animal.Verify(s => s.ApplySessionStartedAsync("mouse-1", Session, Id.OccurredAt, true,
            It.IsAny<CancellationToken>()), Times.Once);
        _animal.Verify(s => s.ApplyBatchAnalysisStartedAsync("mouse-1", Session, "b", Id.OccurredAt, 2,
            It.IsAny<CancellationToken>()), Times.Once);
        _animal.Verify(s => s.ApplyBatchAnalysisEndedAsync("mouse-1", Session, "b", Id.OccurredAt, 2, 1,
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task TrialEvents_CarryTheirValues()
    {
        await Record(ApiEventKind.TrialStarted, new ApiTrialStartedPayload { SessionId = Session, TrialId = 3, Reason = "r" });
        await Record(ApiEventKind.IntertrialSegmentationSave,
            new ApiIntertrialSavePayload { SessionId = Session, TrialId = 3, BatchId = "b", Location = "/x" });
        await Record(ApiEventKind.TrialPelletSeen, new ApiTrialSeenPayload { SessionId = Session, TrialId = 3, BatchId = "ignored" });

        _animal.Verify(s => s.ApplyTrialEventAsync("mouse-1", ApiEventKind.TrialStarted,
            It.Is<TrialEventValues>(v => v.TrialId == 3 && v.Reason == "r" && v.When == Id.OccurredAt),
            It.IsAny<CancellationToken>()), Times.Once);
        _animal.Verify(s => s.ApplyTrialEventAsync("mouse-1", ApiEventKind.IntertrialSegmentationSave,
            It.Is<TrialEventValues>(v => v.BatchId == "b" && v.Location == "/x"), It.IsAny<CancellationToken>()),
            Times.Once);
        _animal.Verify(s => s.ApplyTrialEventAsync("mouse-1", ApiEventKind.TrialPelletSeen,
            It.Is<TrialEventValues>(v => v.BatchId == null), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task IntertrialResponse_PassesTheIdentity()
    {
        var data = new IntertrialResponse();
        await Record(ApiEventKind.IntertrialResponse,
            new ApiIntertrialResponsePayload { SessionId = Session, TrialId = 3, BatchId = "b", ResponseData = data });

        _animal.Verify(s => s.ReplaceIntertrialResultAsync("mouse-1", Session, 3, "b", data, Id,
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AutoClamp_CarriesTheContextSessionAttemptAndKnownFlag_EvenWithNoPayload()
    {
        await Record(ApiEventKind.AutoClampDisengaged, null);

        _animal.Verify(s => s.ApplyAutoClampEventAsync("mouse-1", ApiEventKind.AutoClampDisengaged,
            It.Is<AutoClampEventValues>(v => v.SessionId == Session && v.Event == Id && v.Attempt == Attempt
                && v.SessionKnown && v.Intensity == null),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task SystemStatus_UsesThePayloadsAnimal_AndCountChanges_TheContextDay()
    {
        var status = new ApiSystemStatus
        {
            Animal = new ApiAnimalStatus { Identifier = "mouse-2" },
            Project = new ApiProjectStatus { DayPath = "/d/20261103/agx" }
        };
        await Record(ApiEventKind.SystemStatus, status);
        await Record(ApiEventKind.DayReachCountChanged, new ApiCountChangePayload { Count = 9 });

        _animal.Verify(s => s.AddReachStatusIfChangedAsync("mouse-2", It.IsAny<ApiReachStatus>(),
            It.IsAny<ApiReachStatus>(), new DateOnly(2026, 11, 3), Id, It.IsAny<CancellationToken>()), Times.Once);
        _animal.Verify(s => s.ApplyReachCountChangeAsync("mouse-1", ReachCountScope.Day, ReachCountField.Reaches, 9,
            Day, Id, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AnimalEvents_UseTheStatusAnimal()
    {
        var status = new ApiAnimalStatus { Identifier = "mouse-3" };
        await Record(ApiEventKind.AnimalUpdated, status, Context with { AnimalIdentifier = null });

        _animal.Verify(s => s.AddAnimalHistoryAsync(status, Id, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Outcomes_NoAnimal_NoPayload_NotStored()
    {
        var noAnimal = Context with { AnimalIdentifier = null };

        Assert.Equal(RecordOutcome.NoAnimal, (await Record(ApiEventKind.SessionStarted,
            new ApiSessionStartedPayload { SessionId = Session }, noAnimal)).Outcome);
        Assert.Equal(RecordOutcome.NoAnimal, (await Record(ApiEventKind.SystemStatus, new ApiSystemStatus())).Outcome);
        Assert.Equal(RecordOutcome.NoAnimal, (await Record(ApiEventKind.AnimalSelected,
            new ApiAnimalStatus { Identifier = " " })).Outcome);
        Assert.Equal(RecordOutcome.NoPayload, (await Record(ApiEventKind.SessionStarted, null)).Outcome);
        Assert.Equal(RecordOutcome.NoPayload, (await Record(ApiEventKind.AlarmChanged, new ApiDetectorStatus())).Outcome);
        Assert.Equal(RecordOutcome.NotStored, (await Record(ApiEventKind.DayStarted, new ApiDayStartedPayload())).Outcome);
        _animal.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task StoreException_IsFailed_AndConflict_IsReported()
    {
        _animal.Setup(s => s.ApplySessionStartedAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime>(),
                It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("boom"));
        _animal.Setup(s => s.AddAnimalHistoryAsync(It.IsAny<ApiAnimalStatus>(), Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WriteResult("AnimalHistory: Name differs"));

        Assert.Equal(RecordOutcome.Failed, (await Record(ApiEventKind.SessionStarted,
            new ApiSessionStartedPayload { SessionId = Session })).Outcome);

        var conflict = await Record(ApiEventKind.AnimalSelected, new ApiAnimalStatus { Identifier = "mouse-1" });
        Assert.Equal((RecordOutcome.Conflict, "AnimalHistory: Name differs"), (conflict.Outcome, conflict.Conflict));
    }

    [Fact]
    public async Task Cancellation_Propagates()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        _animal.Setup(s => s.ApplySessionStartedAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime>(),
                It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException(cts.Token));

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            Record(ApiEventKind.SessionStarted, new ApiSessionStartedPayload { SessionId = Session }, ct: cts.Token));
    }
}
