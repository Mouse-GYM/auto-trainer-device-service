using System.Text.Json;
using System.Text.Json.Nodes;
using AutoTrainer.Api.ApiTypes;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AutoTrainer.Api.Tests.EventFiles;

// One scripted day, recorded live through the device and loaded from files, must leave the same database. The
// clock's zone (Denver) differs from the host's, so a path that used the host zone would diverge.
public class LiveAndFileEquivalenceTests
{
    private const string A = LoaderRig.Mouse;
    private const string B = "bbbbbbbb-0000-4000-8000-000000000000";
    private const string S1 = "11111111-1111-4111-8111-111111111111";
    private const string S2 = "22222222-2222-4222-8222-222222222222";
    private const string B1 = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa";

    private static readonly DateOnly Day = new(2026, 11, 11);

    private static DateTime L(int minute, int second, int ms = 0) =>
        new DateTime(2026, 11, 11, 0, minute, second).AddMilliseconds(ms);

    private static readonly FixtureRow MissedCount = Rows.DayReachCount(L(1, 10), 2);
    private static readonly FixtureRow MissedTrialEvent = Rows.TrialEnded(L(2, 9), S2, 2);
    private static readonly FixtureRow MissedBatchStart = Rows.BatchStarted(L(1, 7), S1, B1);
    private static readonly FixtureRow MissedEngaged = Rows.Clamp(L(2, 6), ApiEventKind.AutoClampEngaged, 90);
    private static readonly FixtureRow MissedSessionStart = Rows.SessionStarted(L(2, 0), S2);
    private static readonly FixtureRow MissedDayStarted = Rows.DayStarted(L(0, 0), Day);
    private static readonly FixtureRow MissedAutoClampOff = Rows.AutoClampEnabled(L(1, 13), false);

    private static readonly FixtureRow Alarm = Rows.Alarm(L(1, 11), true);

    private static readonly FixtureRow[] Script =
    [
        Rows.Status(L(0, 0, 500), A, null, Day.AddDays(-1), 10, 3, autoClamp: true),
        Rows.DayReachCount(L(0, 0, 600), 1),
        MissedDayStarted,
        Rows.DayReachCount(L(0, 2), 1),
        Rows.AnimalSelected(L(0, 3), A),
        Rows.SessionStarted(L(1, 0), S1),
        Rows.TrialStarted(L(1, 1), S1, 1),
        Rows.Clamp(L(1, 2), ApiEventKind.AutoClampEngaged, 100),
        Rows.Tone(L(1, 3)),
        Rows.Clamp(L(1, 4), ApiEventKind.AutoClampPreDisengage, 20),
        Rows.Clamp(L(1, 5), ApiEventKind.AutoClampDisengaged, 63),
        Rows.TrialCaptureEnded(L(1, 5, 500), S1, 1),
        Rows.TrialEnded(L(1, 6), S1, 1),
        MissedBatchStart,
        Rows.IntertrialResponse(L(1, 8), S1, 1, B1),
        Rows.BatchEnded(L(1, 9), S1, B1),
        MissedCount,
        Alarm,
        // The same millisecond, told apart by index alone.
        Rows.Alarm(L(1, 11), false) with { Index = Alarm.Index + 1 },
        Rows.SessionEnded(L(1, 12), S1),
        MissedAutoClampOff,
        MissedSessionStart,
        // A round trip between animals inside one attempt: A, Engaged, B, A, Disengaged.
        Rows.Clamp(L(2, 1), ApiEventKind.AutoClampEngaged, 100),
        Rows.AnimalSelected(L(2, 2), B, "Other"),
        Rows.Clamp(L(2, 3), ApiEventKind.AutoClampPreDisengage, 20),
        Rows.AnimalSelected(L(2, 4), A),
        Rows.Clamp(L(2, 5), ApiEventKind.AutoClampDisengaged, 63),
        MissedEngaged,
        Rows.Clamp(L(2, 7), ApiEventKind.AutoClampDisengaged, 60),
        Rows.TrialStarted(L(2, 8), S2, 2),
        Rows.TrialCaptureEnded(L(2, 8, 500), S2, 2),
        MissedTrialEvent,
        // A relaunch leaves the setting unknown until it is reported again, here in the middle of the trial.
        Rows.ApplicationLaunched(L(2, 9, 100)),
        Rows.TrialStarted(L(2, 9, 200), S2, 3),
        Rows.AutoClampEnabled(L(2, 9, 300), true),
        Rows.TrialCaptureEnded(L(2, 9, 400), S2, 3),
        Rows.SessionEnded(L(2, 10), S2)
    ];

    private static readonly FixtureRow[] Gaps =
    [
        MissedCount, MissedTrialEvent, MissedBatchStart, MissedEngaged, MissedSessionStart, MissedDayStarted,
        MissedAutoClampOff
    ];

    [Fact]
    public async Task LiveAndFile_LeaveTheSameDatabase_AndAFileLoadAfterLiveChangesNothing()
    {
        using var live = new LoaderRig();
        live.Files.Write(Day, Script);
        await EventFileLoaderTests.RaiseLiveAsync(live.Device, Script);

        using var file = new LoaderRig();
        file.Files.Write(Day, Script);
        var result = await file.LoadAsync(Day);
        Assert.Empty(result.Problems);
        Assert.Empty(result.UnclosedSessions);

        var expected = await DumpAsync(file);
        Assert.Equal(expected, await DumpAsync(live));

        await live.LoadAsync(Day);
        Assert.Equal(expected, await DumpAsync(live));
    }

    [Fact]
    public async Task LiveWithGaps_ThenFile_EqualsTheFileLoad()
    {
        using var file = new LoaderRig();
        file.Files.Write(Day, Script);
        await file.LoadAsync(Day);

        using var gappy = new LoaderRig();
        gappy.Files.Write(Day, Script);
        await EventFileLoaderTests.RaiseLiveAsync(gappy.Device, Script.Where(r => !Gaps.Contains(r)));
        await gappy.LoadAsync(Day);

        Assert.Equal(await DumpAsync(file), await DumpAsync(gappy));
    }

    private static readonly string[] Dropped =
    [
        "id", "createdAt", "updatedAt", "deletedAt", "sessionId", "batchAnalysisId", "trialId", "intertrialResultId",
        "session", "batchAnalysis", "trial", "intertrialResult", "trials", "batchAnalyses", "autoClampAttempts",
        "rawReachEvents", "handReachEvents", "otherReachEvents"
    ];

    private static JsonObject Strip(object entity, params (string Key, string? Value)[] keys)
    {
        var node = JsonSerializer.SerializeToNode(entity, entity.GetType(), JsonDefaults.CamelCase)!.AsObject();
        foreach (var key in Dropped)
            node.Remove(key);
        foreach (var (key, value) in keys)
            node[key] = value;
        return node;
    }

    // Every table, with keys replaced by natural keys and Id, CreatedAt and UpdatedAt left out.
    private static async Task<string> DumpAsync(LoaderRig rig)
    {
        var dump = new JsonObject();

        foreach (var animal in new[] { A, B })
        {
            if (!File.Exists(rig.Stores.Storage.GetAnimalDatabasePath(animal)))
                continue;

            await using var db = rig.Stores.AnimalDb(animal);
            var sessions = await db.Sessions.AsNoTracking().ToDictionaryAsync(s => s.Id);
            var batches = await db.BatchAnalyses.AsNoTracking().ToDictionaryAsync(b => b.Id);
            var trials = await db.Trials.AsNoTracking().ToDictionaryAsync(t => t.Id);
            var results = await db.IntertrialResults.AsNoTracking().ToDictionaryAsync(r => r.Id);
            string TrialKey(int id) => $"{sessions[trials[id].SessionId].Identifier}/{trials[id].Identifier}";

            dump[animal] = new JsonObject
            {
                ["sessions"] = new JsonArray([.. sessions.Values.OrderBy(s => s.Identifier).Select(s => Strip(s))]),
                ["batches"] = new JsonArray([.. batches.Values.OrderBy(b => b.Identifier)
                    .Select(b => Strip(b, ("session", sessions[b.SessionId].Identifier)))]),
                ["trials"] = new JsonArray([.. trials.Values.OrderBy(t => TrialKey(t.Id))
                    .Select(t => Strip(t, ("key", TrialKey(t.Id)),
                        ("batch", t.BatchAnalysisId is { } b ? batches[b].Identifier : null)))]),
                ["results"] = new JsonArray([.. results.Values.OrderBy(r => TrialKey(r.TrialId))
                    .Select(r => Strip(r, ("trial", TrialKey(r.TrialId))))]),
                ["raw"] = new JsonArray([.. (await db.RawReachEvents.AsNoTracking().ToListAsync())
                    .OrderBy(r => TrialKey(r.TrialId)).ThenBy(r => r.Id)
                    .Select(r => Strip(r, ("trial", TrialKey(r.TrialId))))]),
                ["hand"] = new JsonArray([.. (await db.HandReachEvents.AsNoTracking().ToListAsync())
                    .OrderBy(r => TrialKey(results[r.IntertrialResultId].TrialId)).ThenBy(r => r.Id)
                    .Select(r => Strip(r, ("trial", TrialKey(results[r.IntertrialResultId].TrialId))))]),
                ["other"] = new JsonArray([.. (await db.OtherReachEvents.AsNoTracking().ToListAsync())
                    .OrderBy(r => TrialKey(results[r.IntertrialResultId].TrialId)).ThenBy(r => r.Id)
                    .Select(r => Strip(r, ("trial", TrialKey(results[r.IntertrialResultId].TrialId))))]),
                ["attempts"] = new JsonArray([.. (await db.AutoClampAttempts.AsNoTracking().ToListAsync())
                    .OrderBy(a => a.OccurredAt).ThenBy(a => a.EventIndex)
                    .Select(a => Strip(a, ("session", a.SessionId is { } s ? sessions[s].Identifier : null)))]),
                ["totals"] = new JsonArray([.. (await db.ReachStatusTotals.AsNoTracking().ToListAsync())
                    .OrderBy(r => r.OccurredAt).ThenBy(r => r.EventIndex).Select(r => Strip(r))]),
                ["days"] = new JsonArray([.. (await db.ReachStatusDays.AsNoTracking().ToListAsync())
                    .OrderBy(r => r.OccurredAt).ThenBy(r => r.EventIndex).Select(r => Strip(r))]),
                ["history"] = new JsonArray([.. (await db.AnimalHistory.AsNoTracking().ToListAsync())
                    .OrderBy(r => r.OccurredAt).ThenBy(r => r.EventIndex).Select(r => Strip(r))])
            };
        }

        await using var device = rig.Stores.DeviceDb();
        dump["alarms"] = new JsonArray([.. (await device.AlarmHistory.AsNoTracking().ToListAsync())
            .OrderBy(r => r.OccurredAt).ThenBy(r => r.EventIndex).Select(r => Strip(r))]);
        dump["registry"] = new JsonArray([.. (await device.Animals.AsNoTracking().ToListAsync())
            .OrderBy(r => r.Identifier).Select(r => Strip(r))]);

        return dump.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }
}
