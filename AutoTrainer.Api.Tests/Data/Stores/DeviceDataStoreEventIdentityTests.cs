using AutoTrainer.Api.ApiTypes;
using AutoTrainer.Api.Data;
using AutoTrainer.Api.Data.Entities;
using AutoTrainer.Api.Endpoints;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AutoTrainer.Api.Tests.Data.Stores;

public class DeviceDataStoreEventIdentityTests
{
    private static readonly PageRequest Page = PageRequest.From(null, null);
    private static readonly DateTime When = EventTime.RoundToMilliseconds(DateTime.UtcNow.AddDays(-2));

    private static ApiEmergencyStopPayload Stop(string reason = "user-button") => new() { Reason = reason };

    [Fact]
    public async Task AlarmAndDetector_AreRecordedOncePerIdentity_AndReadByEventTime()
    {
        var (factory, store) = TestDeviceStore.CreateMigrated();
        using (factory)
        {
            var alarm = new ApiAlarmStatus { AlarmId = ApiAlarmKind.AnimalMissing, IsActive = true };
            Assert.Null((await store.AddAlarmHistoryAsync(alarm, new EventIdentity(When, 1))).Conflict);
            Assert.Null((await store.AddAlarmHistoryAsync(alarm, new EventIdentity(When, 1))).Conflict);

            var changed = new ApiAlarmStatus { AlarmId = ApiAlarmKind.AnimalMissing, IsActive = false };
            Assert.Contains("IsActive", (await store.AddAlarmHistoryAsync(changed, new EventIdentity(When, 1))).Conflict);

            var detector = new ApiDetectorStatus { DetectorId = ApiDetectorKind.FrontDoor, IsActive = true };
            await store.AddDetectorHistoryAsync(detector, new EventIdentity(When, 2));
            await store.AddDetectorHistoryAsync(detector, new EventIdentity(When, 2));

            var alarms = await store.GetAlarmsAsync(When.AddDays(-1), [], null, Page);
            var single = Assert.Single(alarms.Items);
            Assert.Equal(When, single.ObservedAt);
            Assert.True(single.IsActive);
            Assert.Empty((await store.GetAlarmsAsync(When.AddMinutes(1), [], null, Page)).Items);

            Assert.Equal(When, Assert.Single((await store.GetDetectorsAsync(When.AddDays(-1), [], null, Page)).Items)
                .ObservedAt);
        }
    }

    [Fact]
    public async Task Emergencies_InOneMillisecond_AreOrderedByEventIndex()
    {
        var (factory, store) = TestDeviceStore.CreateMigrated();
        using (factory)
        {
            await store.AddEmergencyStopAsync(Stop("later"), When, 20);
            await store.AddEmergencyStopAsync(Stop("earlier"), When, 10);

            var all = await store.GetEmergenciesAsync(When.AddDays(-1), [], [], [], Page);
            Assert.Equal(["later", "earlier"], all.Items.Select(e => e.ReasonText));

            var first = await store.GetEmergenciesAsync(When.AddDays(-1), [], [], [], PageRequest.From(1, 1));
            var second = await store.GetEmergenciesAsync(When.AddDays(-1), [], [], [], PageRequest.From(2, 1));
            Assert.Equal("later", Assert.Single(first.Items).ReasonText);
            Assert.Equal("earlier", Assert.Single(second.Items).ReasonText);
        }
    }

    [Fact]
    public async Task EmergencyRepeats_ReturnTheRow_FillAMissingStamp_AndReportDifferences()
    {
        var (factory, store) = TestDeviceStore.CreateMigrated();
        using (factory)
        {
            var (id, conflict) = await store.AddEmergencyStopAsync(Stop(), When, 7);
            Assert.Null(conflict);

            var (repeatId, repeatConflict) = await store.AddEmergencyStopAsync(Stop(), When, 7);
            Assert.Equal(id, repeatId);
            Assert.Null(repeatConflict);

            var sent = When.AddSeconds(2);
            await store.AddEmergencyStopAsync(Stop(), When, 7, notificationSentAt: sent);
            await store.AddEmergencyStopAsync(Stop(), When, 7, notificationSentAt: sent.AddSeconds(5));

            var (_, differs) = await store.AddEmergencyStopAsync(Stop("other"), When, 7);
            Assert.Contains("ReasonText", differs);

            var (kindId, kindConflict) = await store.AddEmergencyResumeAsync(
                new ApiEmergencyResumePayload { Reason = "user-button" }, When, 7, notificationSentAt: sent);
            Assert.Null(kindId);
            Assert.Contains("Kind", kindConflict);

            using var db = factory.CreateDbContext();
            var row = await db.EmergencyStopHistory.SingleAsync();
            Assert.Equal((ApiEventKind.EmergencyStop, "user-button", sent),
                (row.Kind, row.ReasonText, row.NotificationSentAt!.Value));
        }
    }

    [Fact]
    public async Task EventLoadRuns_AndTheLatestConfiguration_RoundTrip()
    {
        var (factory, store) = TestDeviceStore.CreateMigrated();
        using (factory)
        {
            Assert.Null(await store.GetLatestSystemConfigurationAsync());

            await store.AddSystemConfigurationAsync(new ApiSystemConfiguration { DeviceId = "a", DataLocation = "/a" });
            await store.AddSystemConfigurationAsync(new ApiSystemConfiguration { DeviceId = "b", DataLocation = "/b" });
            Assert.Equal(("b", "/b"), ((await store.GetLatestSystemConfigurationAsync())!.DeviceId,
                (await store.GetLatestSystemConfigurationAsync())!.DataLocation));

            await store.AddEventLoadRunAsync(new EventLoadRun
            {
                Caller = "job", Day = new DateOnly(2026, 11, 11), Outcome = "completed", ResultJson = "{\"a\":[1,2]}"
            });

            using var db = factory.CreateDbContext();
            var run = await db.EventLoadRuns.SingleAsync();
            Assert.Equal(("job", "{\"a\":[1,2]}"), (run.Caller, run.ResultJson));
        }
    }
}
