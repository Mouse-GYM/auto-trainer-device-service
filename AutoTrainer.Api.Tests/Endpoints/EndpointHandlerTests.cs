using AutoTrainer.Api.ApiTypes;
using AutoTrainer.Api.Contracts;
using AutoTrainer.Api.Data.Stores;
using AutoTrainer.Api.Endpoints;
using Microsoft.AspNetCore.Http.HttpResults;
using Moq;
using Xunit;

namespace AutoTrainer.Api.Tests.Endpoints;

// Endpoint-owned behavior only (request parsing + result type). The resolution/paging/filter logic itself is
// covered by the helper and store tests. AutotrainerDevice is not constructed here (its state is not settable
// from a unit test); the /reaches resolution path is covered by AnimalResolutionTests + AnimalDataStoreTests.
public class EndpointHandlerTests
{
    [Fact]
    public void GetApiEventHistory_ValidRequest_Returns404()
    {
        var result = DeviceEndpoints.GetApiEventHistory(within: "24h", kind: ["SessionStarted"], page: null, pageSize: null);
        Assert.IsType<NotFound<string>>(result);
    }

    [Fact]
    public void GetApiEventHistory_BadWindow_Returns400()
    {
        var result = DeviceEndpoints.GetApiEventHistory(within: "banana", kind: null, page: null, pageSize: null);
        Assert.IsType<BadRequest<string>>(result);
    }

    [Fact]
    public void GetApiEventHistory_InvalidKind_Returns400()
    {
        var result = DeviceEndpoints.GetApiEventHistory(within: null, kind: ["NotAnEvent"], page: null, pageSize: null);
        Assert.IsType<BadRequest<string>>(result);
    }

    [Fact]
    public async Task GetAlarms_BadWindow_Returns400()
    {
        var (factory, store) = TestDeviceStore.CreateMigrated();
        using (factory)
        {
            var result = await DeviceEndpoints.GetAlarms("banana", null, null, null, null, store, CancellationToken.None);
            Assert.IsType<BadRequest<string>>(result);
        }
    }

    [Fact]
    public async Task GetAlarms_InvalidAlarmId_Returns400()
    {
        var (factory, store) = TestDeviceStore.CreateMigrated();
        using (factory)
        {
            var result = await DeviceEndpoints.GetAlarms(null, ["NotAKind"], null, null, null, store, CancellationToken.None);
            Assert.IsType<BadRequest<string>>(result);
        }
    }

    [Fact]
    public async Task GetTrials_UnsupportedSortField_Returns400()
    {
        // Sort validation runs before any resolution/store access, so the collaborators are never touched.
        var result = await SessionEndpoints.GetTrials("session", animal: null, analysisPerformed: null,
            sort: "bogus", page: null, pageSize: null,
            device: null!, store: null!, storage: null!, ct: CancellationToken.None);
        Assert.IsType<BadRequest<string>>(result);
    }

    [Fact]
    public async Task GetTrial_UnknownExpandToken_Returns400()
    {
        // Expand parsing runs before any resolution/store access, so the collaborators are never touched.
        var result = await SessionEndpoints.GetTrial("session", trialId: 1, animal: null, expand: "bogus",
            device: null!, store: null!, storage: null!, ct: CancellationToken.None);
        Assert.IsType<BadRequest<string>>(result);
    }

    [Fact]
    public async Task GetSessionsCount_BadWindow_Returns400()
    {
        // Window parsing runs before any resolution/store access, so the collaborators are never touched.
        var result = await SessionEndpoints.GetSessionsCount(within: "banana", animal: null,
            isAnalysisDeferred: null, requirePelletSeen: null, requireAnimalSeen: null, requireRightHandSeen: null,
            requireReaches: null, requireAnalyzedTrials: null, longerThanSeconds: null, autoClampEvasion: null,
            device: null!, store: null!, storage: null!, ct: CancellationToken.None);
        Assert.IsType<BadRequest<string>>(result);
    }

    [Theory]
    [InlineData(-1.0)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public async Task GetSessions_InvalidLongerThanSeconds_Returns400(double longerThanSeconds)
    {
        var result = await SessionEndpoints.GetSessions(within: null, animal: null, isAnalysisDeferred: null,
            requirePelletSeen: null, requireAnimalSeen: null, requireRightHandSeen: null, requireReaches: null,
            requireAnalyzedTrials: null, longerThanSeconds: longerThanSeconds, autoClampEvasion: null, page: null,
            pageSize: null, device: null!, store: null!, storage: null!, ct: CancellationToken.None);
        Assert.IsType<BadRequest<string>>(result);
    }

    [Theory]
    [InlineData("none")]
    [InlineData("0")]
    [InlineData("maybe")]
    [InlineData("confirmed,undetermined")]
    public async Task GetSessions_InvalidAutoClampEvasion_ReturnsBadRequest(string autoClampEvasion)
    {
        var list = await SessionEndpoints.GetSessions(within: null, animal: null, isAnalysisDeferred: null,
            requirePelletSeen: null, requireAnimalSeen: null, requireRightHandSeen: null, requireReaches: null,
            requireAnalyzedTrials: null, longerThanSeconds: null, autoClampEvasion: autoClampEvasion, page: null,
            pageSize: null, device: null!, store: null!, storage: null!, ct: CancellationToken.None);
        Assert.IsType<BadRequest<string>>(list);

        var count = await SessionEndpoints.GetSessionsCount(within: null, animal: null, isAnalysisDeferred: null,
            requirePelletSeen: null, requireAnimalSeen: null, requireRightHandSeen: null, requireReaches: null,
            requireAnalyzedTrials: null, longerThanSeconds: null, autoClampEvasion: autoClampEvasion,
            device: null!, store: null!, storage: null!, ct: CancellationToken.None);
        Assert.IsType<BadRequest<string>>(count);
    }

    [Theory]
    [InlineData("confirmed", AutoClampEvasion.Confirmed)]
    [InlineData("Undetermined", AutoClampEvasion.Undetermined)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public async Task GetSessions_PassesAutoClampEvasionToTheStore(string? raw, AutoClampEvasion? expected)
    {
        using var rig = new ReportTestRig(ReportTestRig.UtcMinus7);
        await rig.SelectAsync("mouse-1", "Lingo");
        var store = new Mock<IAnimalDataStore>();

        await SessionEndpoints.GetSessions(within: null, animal: null, isAnalysisDeferred: null,
            requirePelletSeen: null, requireAnimalSeen: null, requireRightHandSeen: null, requireReaches: null,
            requireAnalyzedTrials: null, longerThanSeconds: null, autoClampEvasion: raw, page: null, pageSize: null,
            device: rig.Device, store: store.Object, storage: rig.Storage, ct: CancellationToken.None);
        await SessionEndpoints.GetSessionsCount(within: null, animal: null, isAnalysisDeferred: null,
            requirePelletSeen: null, requireAnimalSeen: null, requireRightHandSeen: null, requireReaches: null,
            requireAnalyzedTrials: null, longerThanSeconds: null, autoClampEvasion: raw,
            device: rig.Device, store: store.Object, storage: rig.Storage, ct: CancellationToken.None);

        var filter = new SessionFilter(AutoClampEvasion: expected);
        store.Verify(s => s.GetSessionsAsync("mouse-1", filter, It.IsAny<PageRequest>(), It.IsAny<CancellationToken>()),
            Times.Once);
        store.Verify(s => s.CountSessionsAsync("mouse-1", filter, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task GetRawReachesCount_BadWindow_Returns400()
    {
        var result = await ReachEndpoints.GetRawReachesCount(within: "banana", animal: null, method: null,
            outcome: null, device: null!, store: null!, storage: null!, ct: CancellationToken.None);
        Assert.IsType<BadRequest<string>>(result);
    }

    [Fact]
    public async Task GetHandReaches_BadWindow_Returns400()
    {
        var result = await ReachEndpoints.GetHandReaches(within: "banana", animal: null, method: null,
            outcome: null, page: null, pageSize: null, device: null!, store: null!, storage: null!,
            ct: CancellationToken.None);
        Assert.IsType<BadRequest<string>>(result);
    }

    [Fact]
    public async Task GetHandReachesCount_BadWindow_Returns400()
    {
        var result = await ReachEndpoints.GetHandReachesCount(within: "banana", animal: null, method: null,
            outcome: null, device: null!, store: null!, storage: null!, ct: CancellationToken.None);
        Assert.IsType<BadRequest<string>>(result);
    }

    [Fact]
    public async Task GetOtherReaches_BadWindow_Returns400()
    {
        var result = await ReachEndpoints.GetOtherReaches(within: "banana", animal: null, method: null,
            outcome: null, page: null, pageSize: null, device: null!, store: null!, storage: null!,
            ct: CancellationToken.None);
        Assert.IsType<BadRequest<string>>(result);
    }

    [Fact]
    public async Task GetOtherReachesCount_BadWindow_Returns400()
    {
        var result = await ReachEndpoints.GetOtherReachesCount(within: "banana", animal: null, method: null,
            outcome: null, device: null!, store: null!, storage: null!, ct: CancellationToken.None);
        Assert.IsType<BadRequest<string>>(result);
    }

    [Fact]
    public async Task GetIntertrialResults_BadWindow_Returns400()
    {
        var result = await IntertrialResultEndpoints.GetIntertrialResults(within: "banana", animal: null,
            page: null, pageSize: null, device: null!, store: null!, storage: null!, ct: CancellationToken.None);
        Assert.IsType<BadRequest<string>>(result);
    }

    [Fact]
    public async Task GetIntertrialResultsCount_BadWindow_Returns400()
    {
        var result = await IntertrialResultEndpoints.GetIntertrialResultsCount(within: "banana", animal: null,
            device: null!, store: null!, storage: null!, ct: CancellationToken.None);
        Assert.IsType<BadRequest<string>>(result);
    }

    [Fact]
    public async Task GetSession_UnsupportedSortField_Returns400()
    {
        // Expand + sort validation run before any resolution/store access, so the collaborators are never touched.
        var result = await SessionEndpoints.GetSession("session", animal: null, expand: "trials", sort: "bogus",
            device: null!, store: null!, storage: null!, ct: CancellationToken.None);
        Assert.IsType<BadRequest<string>>(result);
    }

    [Fact]
    public async Task GetEmergencies_BadWindow_Returns400()
    {
        var (factory, store) = TestDeviceStore.CreateMigrated();
        using (factory)
        {
            var result = await DeviceEndpoints.GetEmergencies("banana", null, null, null, null, store, CancellationToken.None);
            Assert.IsType<BadRequest<string>>(result);
        }
    }

    [Fact]
    public async Task GetEmergencies_InvalidKind_Returns400()
    {
        var (factory, store) = TestDeviceStore.CreateMigrated();
        using (factory)
        {
            var result = await DeviceEndpoints.GetEmergencies(null, ["NotAnEvent"], null, null, null, store, CancellationToken.None);
            Assert.IsType<BadRequest<string>>(result);
        }
    }

    // A real ApiEventKind that this table never holds: rejected rather than silently returning an empty page.
    [Fact]
    public async Task GetEmergencies_NonEmergencyKind_Returns400()
    {
        var (factory, store) = TestDeviceStore.CreateMigrated();
        using (factory)
        {
            var result = await DeviceEndpoints.GetEmergencies(null, ["SessionStarted"], null, null, null, store, CancellationToken.None);
            Assert.IsType<BadRequest<string>>(result);
        }
    }

    [Fact]
    public async Task GetEmergencies_Happy_ReturnsOkEnvelope()
    {
        var (factory, store) = TestDeviceStore.CreateMigrated();
        using (factory)
        {
            await store.AddEmergencyStopAsync(
                new ApiEmergencyStopPayload { Reason = "user-button", ActiveAlarms = [ApiAlarmKind.ExternalDoors] },
                DateTime.UtcNow.AddMinutes(-1), eventIndex: 1);

            var result = await DeviceEndpoints.GetEmergencies(null, ["EmergencyStop"], null, null, null, store,
                CancellationToken.None);

            var ok = Assert.IsType<Ok<PagedResult<EmergencyDto>>>(result);
            Assert.Equal(1, ok.Value!.TotalCount);
            Assert.Equal(ApiEventKind.EmergencyStop, ok.Value.Items[0].Kind);
            Assert.Equal([ApiAlarmKind.ExternalDoors], ok.Value.Items[0].ActiveAlarms!);
        }
    }

    // Endpoint-level pass-through of the new filter; the query itself is covered by DeviceDataStoreTests.
    [Fact]
    public async Task GetAlarms_IsEnabledIsPassedThrough()
    {
        var (factory, store) = TestDeviceStore.CreateMigrated();
        using (factory)
        {
            await store.AddAlarmHistoryAsync(new ApiAlarmStatus
            {
                AlarmId = ApiAlarmKind.AnimalMissing, IsActive = true, IsEnabled = true
            }, TestEvents.Next());
            await store.AddAlarmHistoryAsync(new ApiAlarmStatus
            {
                AlarmId = ApiAlarmKind.ExternalDoors, IsActive = true, IsEnabled = false
            }, TestEvents.Next());

            var enabled = await DeviceEndpoints.GetAlarms(null, null, true, null, null, store, CancellationToken.None);
            var ok = Assert.IsType<Ok<PagedResult<AlarmDto>>>(enabled);
            Assert.Equal(1, ok.Value!.TotalCount);
            Assert.True(ok.Value.Items[0].IsEnabled);

            // Omitted means either, so the unfiltered call is unaffected by the new parameter.
            var either = await DeviceEndpoints.GetAlarms(null, null, null, null, null, store, CancellationToken.None);
            Assert.Equal(2, Assert.IsType<Ok<PagedResult<AlarmDto>>>(either).Value!.TotalCount);
        }
    }

    [Fact]
    public async Task GetDetectors_IsEnabledIsPassedThrough()
    {
        var (factory, store) = TestDeviceStore.CreateMigrated();
        using (factory)
        {
            await store.AddDetectorHistoryAsync(new ApiDetectorStatus
            {
                DetectorId = ApiDetectorKind.FrontDoor, IsActive = true, IsEnabled = true
            }, TestEvents.Next());
            await store.AddDetectorHistoryAsync(new ApiDetectorStatus
            {
                DetectorId = ApiDetectorKind.SlidingDoor, IsActive = true, IsEnabled = false
            }, TestEvents.Next());

            var disabled = await DeviceEndpoints.GetDetectors(null, null, false, null, null, store,
                CancellationToken.None);
            var ok = Assert.IsType<Ok<PagedResult<DetectorDto>>>(disabled);
            Assert.Equal(1, ok.Value!.TotalCount);
            Assert.False(ok.Value.Items[0].IsEnabled);
        }
    }

    // Seeds one stop (user-button) and one resume (alarm-monitor-resumed), both recent.
    private static async Task SeedTwoEmergenciesAsync(AutoTrainer.Api.Data.Stores.DeviceDataStore store)
    {
        await store.AddEmergencyStopAsync(new ApiEmergencyStopPayload { Reason = "user-button" },
            DateTime.UtcNow.AddMinutes(-2), eventIndex: 1);
        await store.AddEmergencyResumeAsync(new ApiEmergencyResumePayload { Reason = "alarm-monitor-resumed" },
            DateTime.UtcNow.AddMinutes(-1), eventIndex: 2);
    }

    [Fact]
    public async Task GetEmergencies_CodeFiltersWithinASingleKind()
    {
        var (factory, store) = TestDeviceStore.CreateMigrated();
        using (factory)
        {
            await SeedTwoEmergenciesAsync(store);

            var match = await DeviceEndpoints.GetEmergencies(null, ["EmergencyStop"], ["UserButton"], null, null,
                store, CancellationToken.None);
            Assert.Equal(1, Assert.IsType<Ok<PagedResult<EmergencyDto>>>(match).Value!.TotalCount);

            // Same numeric code, but 201 on the resume side is also UserButton -- and that resume row's reason
            // is AlarmMonitorResumed, so it must not match.
            var noMatch = await DeviceEndpoints.GetEmergencies(null, ["EmergencyResume"], ["201"], null, null,
                store, CancellationToken.None);
            Assert.Equal(0, Assert.IsType<Ok<PagedResult<EmergencyDto>>>(noMatch).Value!.TotalCount);
        }
    }

    // A code is only meaningful once the kind narrows to one direction, so when the request returns both it is
    // ignored outright -- not applied, and not even validated.
    [Fact]
    public async Task GetEmergencies_CodeIsIgnoredWhenAllKindsAreReturned()
    {
        var (factory, store) = TestDeviceStore.CreateMigrated();
        using (factory)
        {
            await SeedTwoEmergenciesAsync(store);

            var noKind = await DeviceEndpoints.GetEmergencies(null, null, ["UserButton"], null, null,
                store, CancellationToken.None);
            Assert.Equal(2, Assert.IsType<Ok<PagedResult<EmergencyDto>>>(noKind).Value!.TotalCount);

            // Asking for both kinds explicitly is the same as asking for all of them.
            var bothKinds = await DeviceEndpoints.GetEmergencies(null, ["EmergencyStop", "EmergencyResume"],
                ["UserButton"], null, null, store, CancellationToken.None);
            Assert.Equal(2, Assert.IsType<Ok<PagedResult<EmergencyDto>>>(bothKinds).Value!.TotalCount);

            // Ignored means ignored: even a nonsense code is not rejected when there is no enum to read it against.
            var nonsense = await DeviceEndpoints.GetEmergencies(null, null, ["NotAReason"], null, null,
                store, CancellationToken.None);
            Assert.Equal(2, Assert.IsType<Ok<PagedResult<EmergencyDto>>>(nonsense).Value!.TotalCount);
        }
    }

    [Fact]
    public async Task GetEmergencies_InvalidCodeForASingleKind_Returns400()
    {
        var (factory, store) = TestDeviceStore.CreateMigrated();
        using (factory)
        {
            var badName = await DeviceEndpoints.GetEmergencies(null, ["EmergencyStop"], ["NotAReason"], null, null,
                store, CancellationToken.None);
            Assert.IsType<BadRequest<string>>(badName);

            // 999 is not a defined member, and a resume-only code is not a stop reason either.
            var badNumber = await DeviceEndpoints.GetEmergencies(null, ["EmergencyStop"], ["999"], null, null,
                store, CancellationToken.None);
            Assert.IsType<BadRequest<string>>(badNumber);

            var wrongDirection = await DeviceEndpoints.GetEmergencies(null, ["EmergencyStop"],
                ["AlarmMonitorResumed"], null, null, store, CancellationToken.None);
            Assert.IsType<BadRequest<string>>(wrongDirection);
        }
    }

    [Fact]
    public async Task GetAlarms_Happy_ReturnsOkEnvelope()
    {
        var (factory, store) = TestDeviceStore.CreateMigrated();
        using (factory)
        {
            await store.AddAlarmHistoryAsync(new ApiAlarmStatus { AlarmId = ApiAlarmKind.AnimalMissing, IsActive = true }, TestEvents.Next());

            var result = await DeviceEndpoints.GetAlarms(null, null, null, null, null, store, CancellationToken.None);

            var ok = Assert.IsType<Ok<PagedResult<AlarmDto>>>(result);
            Assert.Equal(1, ok.Value!.TotalCount);
            Assert.Equal(ApiAlarmKind.AnimalMissing, ok.Value.Items[0].AlarmId);
        }
    }
}
