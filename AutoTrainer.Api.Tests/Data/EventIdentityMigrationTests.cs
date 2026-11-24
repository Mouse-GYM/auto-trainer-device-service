using AutoTrainer.Api.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AutoTrainer.Api.Tests.Data;

public class EventIdentityMigrationTests
{
    [Fact]
    public async Task AnimalDatabase_HasTheIdentityColumnsAndIndexes()
    {
        using var stores = new TestStores();
        await stores.Animal.EnsureAnimalDatabaseAsync("m");
        await using var db = stores.AnimalDb("m");

        var indexes = await Names(db, "index");
        foreach (var name in new[]
                 {
                     "IX_AnimalHistory_OccurredAt_EventIndex", "IX_ReachStatusTotal_OccurredAt_EventIndex",
                     "IX_ReachStatusDay_OccurredAt_EventIndex", "IX_ReachStatusDay_Day_OccurredAt",
                     "IX_AutoClampAttempt_OccurredAt_EventIndex", "IX_IntertrialResult_OccurredAt",
                     "IX_RawReachEvent_OccurredAt", "IX_HandReachEvent_OccurredAt", "IX_OtherReachEvent_OccurredAt",
                     "IX_Session_FirstEventAt"
                 })
            Assert.Contains(name, indexes);

        Assert.Contains("ChangedField", await Columns(db, "ReachStatusDay"));
        Assert.Contains("BatchAnalysisAssignedAt", await Columns(db, "Trial"));
        Assert.Contains("FirstEventAt", await Columns(db, "Session"));
    }

    [Fact]
    public async Task DeviceDatabase_HasTheIdentityColumns_TheRunTable_AndNoCreatedAtHistoryIndexes()
    {
        using var factory = new TestDeviceDbContextFactory();
        await using var db = factory.CreateDbContext();
        await db.Database.MigrateAsync();

        Assert.Contains("EventLoadRun", await Names(db, "table"));

        var indexes = await Names(db, "index");
        Assert.Contains("IX_AlarmHistory_OccurredAt_EventIndex", indexes);
        Assert.Contains("IX_AlarmHistory_AlarmId_OccurredAt", indexes);
        Assert.Contains("IX_DetectorHistory_OccurredAt_EventIndex", indexes);
        Assert.Contains("IX_DetectorHistory_DetectorId_OccurredAt", indexes);
        Assert.Contains("IX_EventLoadRun_StartedAt", indexes);
        Assert.DoesNotContain("IX_AlarmHistory_CreatedAt", indexes);
        Assert.DoesNotContain("IX_AlarmHistory_AlarmId_CreatedAt", indexes);
        Assert.DoesNotContain("IX_DetectorHistory_CreatedAt", indexes);
        Assert.DoesNotContain("IX_DetectorHistory_DetectorId_CreatedAt", indexes);

        Assert.Contains("NameEventIndex", await Columns(db, "Animal"));
    }

    private static async Task<List<string>> Names(DbContext db, string type) =>
        await db.Database.SqlQueryRaw<string>($"SELECT name AS Value FROM sqlite_master WHERE type = '{type}'")
            .ToListAsync();

    private static async Task<List<string>> Columns(DbContext db, string table) =>
        await db.Database.SqlQueryRaw<string>($"SELECT name AS Value FROM pragma_table_info('{table}')").ToListAsync();
}
