using System.Globalization;
using AutoTrainer.Api.ApiTypes;
using AutoTrainer.Api.Contracts;
using Xunit;

namespace AutoTrainer.Api.Tests.Endpoints;

// The 2026-11-04 sample day, seeded through the store with the full-precision times from
// ~/Developer/mousegym/data/20261104/, must reproduce FindTrials.py's own output:
// agents/references/Head fixationV2 for 20261104 to 20261104 for for Lingo00{1,2} agx00{2,3}.csv.
// The sample holds only some trial folders, so exactly those trials are seeded.
public class HeadFixationReportParityTests : IDisposable
{
    private static readonly TimeZoneInfo Denver = TimeZoneInfo.FindSystemTimeZoneById("America/Denver");
    private static readonly DateOnly Day = new(2026, 11, 4);

    private const string Lingo001 = "lingo1";
    private const string Lingo002 = "lingo2";

    private readonly ReportTestRig _rig = new(Denver);

    private static DateTime Local(string time) => TimeZoneInfo.ConvertTimeToUtc(
        DateTime.ParseExact("2026-11-04 " + time, "yyyy-MM-dd HH:mm:ss.ffffff", CultureInfo.InvariantCulture), Denver);

    private async Task SeedAttempt(string animal, string session, string engaged, string? tone, string? pre,
        string disengaged)
    {
        await _rig.ClampAsync(animal, ApiEventKind.AutoClampEngaged, session, Local(engaged), 100);
        if (tone is not null)
            await _rig.ClampAsync(animal, ApiEventKind.AutoClampPlayReleaseTone, session, Local(tone));
        if (pre is not null)
            await _rig.ClampAsync(animal, ApiEventKind.AutoClampPreDisengage, session, Local(pre), 20);
        await _rig.ClampAsync(animal, ApiEventKind.AutoClampDisengaged, session, Local(disengaged), 63);
    }

    private Task SeedTrial(string animal, string session, int id, string started, string captureEnded, string ended) =>
        _rig.CompleteTrialAsync(animal, session, id, Local(started), Local(captureEnded), Local(ended));

    private async Task SeedAgx002()
    {
        await SeedAttempt(Lingo001, "a2-1", "10:49:18.082473", "10:53:18.094054", "10:53:19.119318", "10:53:33.851448");
        await SeedAttempt(Lingo001, "a2-2", "11:29:13.387129", "11:33:13.403177", "11:33:14.424736", "11:33:29.441210");
        await SeedAttempt(Lingo001, "a2-3", "12:37:01.937607", "12:41:01.949752", "12:41:02.964684", "12:41:07.749489");
        await SeedAttempt(Lingo001, "a2-4", "13:38:09.909122", null, null, "13:38:12.694539");
        await SeedAttempt(Lingo001, "a2-5", "17:33:39.949747", "17:37:39.964417", "17:37:40.974180", "17:37:55.216296");

        await SeedTrial(Lingo001, "t2-78", 78, "12:23:31.217594", "12:23:35.547722", "12:23:50.748449");
        await SeedTrial(Lingo001, "t2-79", 79, "12:24:27.619126", "12:24:32.642223", "12:24:49.152984");
        await SeedTrial(Lingo001, "t2-80", 80, "12:29:03.146341", "12:29:07.575445", "12:29:23.086091");
        await SeedTrial(Lingo001, "t2-81", 81, "12:30:25.123754", "12:30:30.378013", "12:30:47.430255");
        await SeedTrial(Lingo001, "t2-82", 82, "12:32:37.130975", "12:32:40.719823", "12:32:54.528382");

        await _rig.DeviceStore.SetAnimalNameAsync(Lingo001, "Lingo001", TestEvents.Next());
    }

    private async Task SeedAgx003()
    {
        await SeedAttempt(Lingo002, "a3-1", "12:29:16.097157", "12:33:16.105026", "12:33:17.115266", "12:33:31.940981");
        await SeedAttempt(Lingo002, "a3-2", "13:34:05.303456", "13:38:05.316535", "13:38:06.329696", "13:38:21.343603");
        await SeedAttempt(Lingo002, "a3-3", "13:47:41.573520", null, null, "13:47:41.827295");

        await SeedTrial(Lingo002, "t3-78", 78, "13:38:11.647418", "13:38:23.449757", "13:45:50.603545");
        await SeedTrial(Lingo002, "t3-79", 79, "13:45:55.547211", "13:46:08.228872", "13:46:36.361862");
        await SeedTrial(Lingo002, "t3-80", 80, "13:47:38.752480", "13:47:41.836657", "13:47:51.633671");
        await SeedTrial(Lingo002, "t3-81", 81, "13:47:52.530162", "13:47:58.060093", "14:00:15.487161");
        await SeedTrial(Lingo002, "t3-81", 82, "13:48:01.832026", "13:48:11.885386", "14:00:38.275215");
        await SeedTrial(Lingo002, "t3-81", 124, "13:58:24.472654", "13:58:40.579853", "14:18:08.413038");
        await SeedTrial(Lingo002, "t3-81", 125, "13:58:44.014380", "14:00:01.213976", "14:20:42.787844");
        await SeedTrial(Lingo002, "t3-126", 126, "14:40:56.578393", "14:41:03.763185", "14:41:22.783075");

        await _rig.DeviceStore.SetAnimalNameAsync(Lingo002, "Lingo002", TestEvents.Next());
    }

    // One CSV data line, formatted the way FindTrials.py writes it.
    private static string ScriptRow(HeadFixationAttemptDto a) => string.Join(",",
        LocalStamp(a.StartTime), LocalStamp(a.EndTime), Hms(a.ElapsedSeconds),
        a.ReloadCount?.ToString(CultureInfo.InvariantCulture) ?? "", Label(a.StartTrial), Label(a.EndTrial),
        a.Success ? "Yes" : "No", a.LongestTrialSeconds is { } s ? Hms(s) : "", Label(a.LongestTrial));

    private static string LocalStamp(DateTime utc) => TimeZoneInfo
        .ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), Denver)
        .ToString("MM_dd HH:mm:ss", CultureInfo.InvariantCulture);

    private static string Hms(int seconds) => $"{seconds / 3600}:{seconds % 3600 / 60:00}:{seconds % 60:00}";

    private static string Label(HeadFixationTrialRefDto? trial) =>
        trial is null ? "" : $"{trial.Day:MM_dd} trial{trial.TrialId:000}";

    private static readonly string[] Agx002Csv =
    [
        "11_04 10:49:18,11_04 10:53:19,0:04:01,,,,Yes,,",
        "11_04 11:29:13,11_04 11:33:14,0:04:01,,,,Yes,,",
        "11_04 12:37:01,11_04 12:41:02,0:04:01,0,11_04 trial082,11_04 trial082,Yes,0:00:04,11_04 trial082",
        "11_04 13:38:09,11_04 13:38:12,0:00:03,0,11_04 trial082,11_04 trial082,No,0:00:04,11_04 trial082",
        "11_04 17:33:39,11_04 17:37:40,0:04:01,0,11_04 trial082,11_04 trial082,Yes,0:00:04,11_04 trial082"
    ];

    private static readonly string[] Agx003Csv =
    [
        "11_04 12:29:16,11_04 12:33:17,0:04:01,,,,Yes,,",
        "11_04 13:34:05,11_04 13:38:06,0:04:01,,,,Yes,,",
        "11_04 13:47:41,11_04 13:47:41,0:00:00,0,11_04 trial080,11_04 trial080,No,0:00:03,11_04 trial080"
    ];

    [Fact]
    public async Task Agx002_ReproducesTheScript()
    {
        await SeedAgx002();

        var report = await _rig.GetOkAsync(Day, Day, Lingo001);

        Assert.Equal(Agx002Csv, report.Attempts.Select(ScriptRow));
        Assert.Equal(new HeadFixationSummaryDto(5, 4, 1, 0.8, 967, 193.4, 241, 0.0, 0), report.Summary);
        Assert.Equal(256, report.Attempts[0].TimeToDisengageSeconds);
        Assert.All(report.Attempts, a => Assert.Equal("Lingo001", a.AnimalName));
    }

    [Fact]
    public async Task Agx003_ReproducesTheScript()
    {
        await SeedAgx003();

        var report = await _rig.GetOkAsync(Day, Day, Lingo002);

        Assert.Equal(Agx003Csv, report.Attempts.Select(ScriptRow));
        Assert.Equal(new HeadFixationSummaryDto(3, 2, 1, 2.0 / 3, 482, 482 / 3.0, 241, null, 0), report.Summary);
    }

    // Both animals under one device: rows interleave by time, but each animal's trials stay its own. A device-wide
    // lookup would give agx002's 17:33:39 attempt agx003's trial126 (14:40:56) and agx003's 13:34:05 attempt
    // agx002's trial082.
    [Fact]
    public async Task All_KeepsTrialLookupPerAnimal()
    {
        await SeedAgx002();
        await SeedAgx003();

        var report = await _rig.GetOkAsync(Day, Day, "all");

        string[] expected =
        [
            Agx002Csv[0], Agx002Csv[1], Agx003Csv[0], Agx002Csv[2], Agx003Csv[1], Agx002Csv[3], Agx003Csv[2],
            Agx002Csv[4]
        ];
        Assert.Equal(expected, report.Attempts.Select(ScriptRow));

        var s = report.Summary;
        Assert.Equal((8, 6, 2, 0.75, 1449, 0.0), (s.AttemptCount, s.SuccessCount, s.FailureCount, s.SuccessRate,
            s.TotalHeadFixedSeconds, s.MeanReloadCount));
        Assert.Equal([Lingo001, Lingo002], report.Animals!.Select(a => a.AnimalIdentifier));
    }

    public void Dispose()
    {
        _rig.Dispose();
        GC.SuppressFinalize(this);
    }
}
