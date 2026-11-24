using System.Globalization;
using AutoTrainer.Api.ApiTypes;
using AutoTrainer.Api.Data;
using AutoTrainer.Api.Data.Entities;
using AutoTrainer.Api.Data.Stores;
using AutoTrainer.Api.Options;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AutoTrainer.Api.Tests.Data.Stores;

public class AnimalDataStoreAutoClampTests : IDisposable
{
    private const string SessionA = "11111111-1111-4111-8111-111111111111";
    private const string SessionB = "22222222-2222-4222-8222-222222222222";

    private readonly string _root;
    private readonly SqliteStorage _storage;
    private readonly AnimalDbContextFactory _factory;
    private readonly TestDeviceDbContextFactory _deviceFactory;
    private readonly DeviceDataStore _deviceStore;
    private readonly AnimalDataStore _store;

    public AnimalDataStoreAutoClampTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "atclamp-" + Guid.NewGuid().ToString("N"));
        _storage = new SqliteStorage(
            Microsoft.Extensions.Options.Options.Create(new DataOptions { SQLLiteLocation = _root }),
            NullLogger<SqliteStorage>.Instance);
        _storage.EnsureDirectories(out _);
        _factory = new AnimalDbContextFactory(_storage);
        (_deviceFactory, _deviceStore) = TestDeviceStore.CreateMigrated();
        _store = new AnimalDataStore(_factory, _storage, _deviceStore, NullLogger<AnimalDataStore>.Instance);
    }

    private static DateTime At(int second) => new(2026, 11, 4, 10, 0, second, DateTimeKind.Utc);

    private Task Apply(ApiEventKind kind, string? session, DateTime when, double? intensity = null,
        double? frequency = null, double? duration = null, AnimalDataStore? store = null) =>
        (store ?? _store).ApplyAutoClampEventAsync("m", kind, new AutoClampEventValues(session, TestEvents.Next(when))
        {
            Intensity = intensity,
            Frequency = frequency,
            Duration = duration
        });

    private List<AutoClampAttempt> Attempts()
    {
        using var db = _factory.Create("m");
        return [.. db.AutoClampAttempts.OrderBy(a => a.Id)];
    }

    private int SessionRowId(string identifier)
    {
        using var db = _factory.Create("m");
        return db.Sessions.Single(s => s.Identifier == identifier).Id;
    }

    [Fact]
    public async Task FullSequence_RecordsOneCompleteAttempt()
    {
        await Apply(ApiEventKind.AutoClampEngaged, SessionA, At(1), intensity: 100);
        await Apply(ApiEventKind.AutoClampPlayReleaseTone, SessionA, At(2), frequency: 7000, duration: 0.5);
        await Apply(ApiEventKind.AutoClampPreDisengage, SessionA, At(3), intensity: 20);
        await Apply(ApiEventKind.AutoClampDisengaged, SessionA, At(4), intensity: 63);

        var attempt = Assert.Single(Attempts());
        Assert.Equal(At(1), attempt.EngagedAt);
        Assert.Equal(100, attempt.EngagedIntensity);
        Assert.Equal(At(2), attempt.ReleaseTonePlayedAt);
        Assert.Equal(7000, attempt.ReleaseToneFrequency);
        Assert.Equal(0.5, attempt.ReleaseToneDuration);
        Assert.Equal(At(3), attempt.PreDisengagedAt);
        Assert.Equal(20, attempt.PreDisengageIntensity);
        Assert.Equal(At(4), attempt.DisengagedAt);
        Assert.Equal(63, attempt.DisengagedIntensity);

        using var db = _factory.Create("m");
        var session = Assert.Single(db.Sessions.ToList());
        Assert.Equal(SessionA, session.Identifier);
        Assert.Null(session.StartedAt);
        Assert.Equal(session.Id, attempt.SessionId);
    }

    [Fact]
    public async Task EngagedThenDisengaged_IsAFailure()
    {
        await Apply(ApiEventKind.AutoClampEngaged, SessionA, At(1), intensity: 100);
        await Apply(ApiEventKind.AutoClampDisengaged, SessionA, At(4), intensity: 63);

        var attempt = Assert.Single(Attempts());
        Assert.Equal(At(1), attempt.EngagedAt);
        Assert.Equal(At(4), attempt.DisengagedAt);
        Assert.Null(attempt.PreDisengagedAt);
        Assert.Null(attempt.ReleaseTonePlayedAt);
    }

    // 2026-11-11 agx003: half the successful attempts have no release tone.
    [Fact]
    public async Task SuccessWithoutReleaseTone_LeavesToneColumnsNull()
    {
        await Apply(ApiEventKind.AutoClampEngaged, SessionA, At(1));
        await Apply(ApiEventKind.AutoClampPreDisengage, SessionA, At(3));
        await Apply(ApiEventKind.AutoClampDisengaged, SessionA, At(4));

        var attempt = Assert.Single(Attempts());
        Assert.Equal(At(3), attempt.PreDisengagedAt);
        Assert.Equal(At(4), attempt.DisengagedAt);
        Assert.Null(attempt.ReleaseTonePlayedAt);
        Assert.Null(attempt.ReleaseToneFrequency);
        Assert.Null(attempt.ReleaseToneDuration);
    }

    [Fact]
    public async Task SecondEngaged_LeavesEarlierAttemptIncomplete()
    {
        await Apply(ApiEventKind.AutoClampEngaged, SessionA, At(1));
        await Apply(ApiEventKind.AutoClampEngaged, SessionA, At(2));
        await Apply(ApiEventKind.AutoClampPreDisengage, SessionA, At(3));
        await Apply(ApiEventKind.AutoClampDisengaged, SessionA, At(4));

        var attempts = Attempts();
        Assert.Equal(2, attempts.Count);

        Assert.Equal(At(1), attempts[0].EngagedAt);
        Assert.Null(attempts[0].PreDisengagedAt);
        Assert.Null(attempts[0].DisengagedAt);

        Assert.Equal(At(2), attempts[1].EngagedAt);
        Assert.Equal(At(3), attempts[1].PreDisengagedAt);
        Assert.Equal(At(4), attempts[1].DisengagedAt);
    }

    [Fact]
    public async Task StrayClosingEvent_DoesNotCloseAnAbandonedAttempt()
    {
        await Apply(ApiEventKind.AutoClampEngaged, SessionA, At(1));
        await Apply(ApiEventKind.AutoClampEngaged, SessionA, At(2));
        await Apply(ApiEventKind.AutoClampDisengaged, SessionA, At(3));
        await Apply(ApiEventKind.AutoClampDisengaged, SessionA, At(4));

        var attempts = Attempts();
        Assert.Equal(3, attempts.Count);

        Assert.Null(attempts[0].DisengagedAt);
        Assert.Equal(At(3), attempts[1].DisengagedAt);

        Assert.Null(attempts[2].EngagedAt);
        Assert.Equal(At(4), attempts[2].DisengagedAt);
        Assert.Equal(attempts[0].SessionId, attempts[2].SessionId);
    }

    [Fact]
    public async Task ClosingEventsWithNoOpenAttempt_AccumulateOnOnePartialRow()
    {
        await Apply(ApiEventKind.AutoClampPreDisengage, SessionA, At(3), intensity: 20);
        await Apply(ApiEventKind.AutoClampDisengaged, SessionA, At(4), intensity: 63);

        var attempt = Assert.Single(Attempts());
        Assert.Null(attempt.EngagedAt);
        Assert.Equal(At(3), attempt.PreDisengagedAt);
        Assert.Equal(At(4), attempt.DisengagedAt);
        Assert.Equal(SessionRowId(SessionA), attempt.SessionId);
    }

    [Fact]
    public async Task ClosingEvents_DoNotCrossSessions()
    {
        await Apply(ApiEventKind.AutoClampEngaged, SessionA, At(1));
        await Apply(ApiEventKind.AutoClampPreDisengage, SessionB, At(3));
        await Apply(ApiEventKind.AutoClampDisengaged, SessionB, At(4));

        var attempts = Attempts();
        Assert.Equal(2, attempts.Count);

        Assert.Equal(SessionRowId(SessionA), attempts[0].SessionId);
        Assert.Equal(At(1), attempts[0].EngagedAt);
        Assert.Null(attempts[0].DisengagedAt);

        Assert.Equal(SessionRowId(SessionB), attempts[1].SessionId);
        Assert.Null(attempts[1].EngagedAt);
        Assert.Equal(At(3), attempts[1].PreDisengagedAt);
        Assert.Equal(At(4), attempts[1].DisengagedAt);
    }

    [Fact]
    public async Task UnknownSession_IsItsOwnGroup()
    {
        await Apply(ApiEventKind.AutoClampEngaged, null, At(1));
        await Apply(ApiEventKind.AutoClampDisengaged, null, At(2));

        await Apply(ApiEventKind.AutoClampEngaged, SessionA, At(3));
        await Apply(ApiEventKind.AutoClampDisengaged, null, At(4));

        var attempts = Attempts();
        Assert.Equal(3, attempts.Count);

        Assert.Null(attempts[0].SessionId);
        Assert.Equal(At(1), attempts[0].EngagedAt);
        Assert.Equal(At(2), attempts[0].DisengagedAt);

        Assert.Equal(SessionRowId(SessionA), attempts[1].SessionId);
        Assert.Null(attempts[1].DisengagedAt);

        Assert.Null(attempts[2].SessionId);
        Assert.Null(attempts[2].EngagedAt);
        Assert.Equal(At(4), attempts[2].DisengagedAt);
    }

    [Fact]
    public async Task RepeatedToneAndPreDisengage_FirstSeenWins()
    {
        await Apply(ApiEventKind.AutoClampEngaged, SessionA, At(1));
        await Apply(ApiEventKind.AutoClampPlayReleaseTone, SessionA, At(2), frequency: 7000, duration: 0.5);
        await Apply(ApiEventKind.AutoClampPlayReleaseTone, SessionA, At(3), frequency: 5000, duration: 1.5);
        await Apply(ApiEventKind.AutoClampPreDisengage, SessionA, At(4), intensity: 20);
        await Apply(ApiEventKind.AutoClampPreDisengage, SessionA, At(5), intensity: 30);

        var attempt = Assert.Single(Attempts());
        Assert.Equal(At(2), attempt.ReleaseTonePlayedAt);
        Assert.Equal(7000, attempt.ReleaseToneFrequency);
        Assert.Equal(0.5, attempt.ReleaseToneDuration);
        Assert.Equal(At(4), attempt.PreDisengagedAt);
        Assert.Equal(20, attempt.PreDisengageIntensity);
    }

    // A fresh store has no in-process state, so pairing can only come from the database.
    [Fact]
    public async Task OpenAttempt_IsFoundAfterARestart()
    {
        await Apply(ApiEventKind.AutoClampEngaged, SessionA, At(1));

        var restarted = new AnimalDataStore(_factory, _storage, _deviceStore, NullLogger<AnimalDataStore>.Instance);
        await Apply(ApiEventKind.AutoClampPreDisengage, SessionA, At(3), store: restarted);
        await Apply(ApiEventKind.AutoClampDisengaged, SessionA, At(4), store: restarted);

        var attempt = Assert.Single(Attempts());
        Assert.Equal(At(1), attempt.EngagedAt);
        Assert.Equal(At(3), attempt.PreDisengagedAt);
        Assert.Equal(At(4), attempt.DisengagedAt);
    }

    [Fact]
    public async Task KnownSession_IsReused()
    {
        await _store.ApplySessionStartedAsync("m", SessionA, At(0), isAnalysisDeferred: true);
        await Apply(ApiEventKind.AutoClampEngaged, SessionA, At(1));

        using var db = _factory.Create("m");
        var session = Assert.Single(db.Sessions.ToList());
        Assert.Equal(At(0), session.StartedAt);
        Assert.Equal(session.Id, Assert.Single(db.AutoClampAttempts.ToList()).SessionId);
    }

    [Fact]
    public async Task UnmappedKind_RecordsNothing()
    {
        await Apply(ApiEventKind.AutoClampEnabledChanged, SessionA, At(1));

        Assert.False(File.Exists(_storage.GetAnimalDatabasePath("m")));
    }

    // The 2026-11-04 agx002 day, one session per attempt as on the device. Expected values are the script's own
    // output: agents/references/Head fixationV2 for 20261104 to 20261104 for for Lingo001 agx002.csv.
    [Fact]
    public async Task SampleDay_ReproducesTheScriptsAttempts()
    {
        (string Time, ApiEventKind Kind, string Session)[] events =
        [
            ("10:49:18.082473", ApiEventKind.AutoClampEngaged, "s1"),
            ("10:53:18.094054", ApiEventKind.AutoClampPlayReleaseTone, "s1"),
            ("10:53:19.119318", ApiEventKind.AutoClampPreDisengage, "s1"),
            ("10:53:33.851448", ApiEventKind.AutoClampDisengaged, "s1"),
            ("11:29:13.387129", ApiEventKind.AutoClampEngaged, "s2"),
            ("11:33:13.403177", ApiEventKind.AutoClampPlayReleaseTone, "s2"),
            ("11:33:14.424736", ApiEventKind.AutoClampPreDisengage, "s2"),
            ("11:33:29.441210", ApiEventKind.AutoClampDisengaged, "s2"),
            ("12:37:01.937607", ApiEventKind.AutoClampEngaged, "s3"),
            ("12:41:01.949752", ApiEventKind.AutoClampPlayReleaseTone, "s3"),
            ("12:41:02.964684", ApiEventKind.AutoClampPreDisengage, "s3"),
            ("12:41:07.749489", ApiEventKind.AutoClampDisengaged, "s3"),
            ("13:38:09.909122", ApiEventKind.AutoClampEngaged, "s4"),
            ("13:38:12.694539", ApiEventKind.AutoClampDisengaged, "s4"),
            ("17:33:39.949747", ApiEventKind.AutoClampEngaged, "s5"),
            ("17:37:39.964417", ApiEventKind.AutoClampPlayReleaseTone, "s5"),
            ("17:37:40.974180", ApiEventKind.AutoClampPreDisengage, "s5"),
            ("17:37:55.216296", ApiEventKind.AutoClampDisengaged, "s5")
        ];

        foreach (var (time, kind, session) in events)
        {
            var when = DateTime.ParseExact("2026-11-04 " + time, "yyyy-MM-dd HH:mm:ss.ffffff",
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
            await Apply(kind, session, when);
        }

        var actual = Attempts().Select(a => (
            Start: a.EngagedAt!.Value.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
            End: (a.PreDisengagedAt ?? a.DisengagedAt)!.Value.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
            Success: a.PreDisengagedAt is not null ? "Yes" : "No"));

        Assert.Equal(
        [
            ("10:49:18", "10:53:19", "Yes"),
            ("11:29:13", "11:33:14", "Yes"),
            ("12:37:01", "12:41:02", "Yes"),
            ("13:38:09", "13:38:12", "No"),
            ("17:33:39", "17:37:40", "Yes")
        ], actual);
    }

    public void Dispose()
    {
        _deviceFactory.Dispose();
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
        GC.SuppressFinalize(this);
    }
}
