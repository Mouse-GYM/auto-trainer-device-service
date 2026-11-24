using AutoTrainer.Api.Analysis;
using AutoTrainer.Api.ApiTypes;
using AutoTrainer.Api.Data;
using AutoTrainer.Api.Data.Stores;
using AutoTrainer.Api.Options;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AutoTrainer.Api.Tests.Data.Stores;

public class AnimalDataStoreHeadFixationTests : IDisposable
{
    private static readonly DateTime From = new(2026, 11, 4, 7, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime To = new(2026, 11, 5, 7, 0, 0, DateTimeKind.Utc);

    private readonly string _root;
    private readonly SqliteStorage _storage;
    private readonly AnimalDbContextFactory _factory;
    private readonly TestDeviceDbContextFactory _deviceFactory;
    private readonly AnimalDataStore _store;

    public AnimalDataStoreHeadFixationTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "athf-" + Guid.NewGuid().ToString("N"));
        _storage = new SqliteStorage(
            Microsoft.Extensions.Options.Options.Create(new DataOptions { SQLLiteLocation = _root }),
            NullLogger<SqliteStorage>.Instance);
        _storage.EnsureDirectories(out _);
        _factory = new AnimalDbContextFactory(_storage);
        (_deviceFactory, var deviceStore) = TestDeviceStore.CreateMigrated();
        _store = new AnimalDataStore(_factory, _storage, deviceStore, NullLogger<AnimalDataStore>.Instance);
    }

    private Task Clamp(ApiEventKind kind, string? session, DateTime when, double? intensity = null,
        double? frequency = null, double? duration = null) =>
        _store.ApplyAutoClampEventAsync("m", kind, new AutoClampEventValues(session, TestEvents.Next(when))
        {
            Intensity = intensity,
            Frequency = frequency,
            Duration = duration
        });

    private Task Trial(ApiEventKind kind, string session, int id, DateTime when) =>
        _store.ApplyTrialEventAsync("m", kind, new TrialEventValues(session, id, null, when));

    [Fact]
    public async Task MissingDatabase_IsEmpty_AndNotCreated()
    {
        var source = await _store.GetHeadFixationSourceAsync("m", From, To);

        Assert.Empty(source.Attempts);
        Assert.Empty(source.Trials);
        Assert.False(File.Exists(_storage.GetAnimalDatabasePath("m")));
    }

    [Fact]
    public async Task Attempts_AreWindowedOnEngagedAt_IncludingIncompleteButNotPartialRows()
    {
        await Clamp(ApiEventKind.AutoClampEngaged, "at-from", From);
        await Clamp(ApiEventKind.AutoClampDisengaged, "at-from", From.AddSeconds(3));
        await Clamp(ApiEventKind.AutoClampEngaged, "before", From.AddSeconds(-1));
        await Clamp(ApiEventKind.AutoClampEngaged, "at-to", To);
        await Clamp(ApiEventKind.AutoClampEngaged, "incomplete", From.AddHours(1));
        await Clamp(ApiEventKind.AutoClampDisengaged, "partial", From.AddHours(2));

        var source = await _store.GetHeadFixationSourceAsync("m", From, To);

        Assert.Equal(["at-from", "incomplete"], source.Attempts.Select(a => a.SessionId));
        Assert.Equal(From.AddSeconds(3), source.Attempts[0].DisengagedAt);
        Assert.Null(source.Attempts[1].DisengagedAt);
    }

    [Fact]
    public async Task Attempts_MapEveryColumn()
    {
        var t = From.AddHours(3);
        await Clamp(ApiEventKind.AutoClampEngaged, "s1", t, intensity: 100);
        await Clamp(ApiEventKind.AutoClampPlayReleaseTone, "s1", t.AddSeconds(240), frequency: 7000, duration: 0.5);
        await Clamp(ApiEventKind.AutoClampPreDisengage, "s1", t.AddSeconds(241), intensity: 20);
        await Clamp(ApiEventKind.AutoClampDisengaged, "s1", t.AddSeconds(255), intensity: 63);
        await Clamp(ApiEventKind.AutoClampEngaged, null, t.AddHours(1));

        var source = await _store.GetHeadFixationSourceAsync("m", From, To);

        var full = source.Attempts[0];
        Assert.Equal(new ClampAttemptRecord("s1", t, 100, t.AddSeconds(240), 7000, 0.5,
            t.AddSeconds(241), 20, t.AddSeconds(255), 63), full);
        Assert.Null(source.Attempts[1].SessionId);
    }

    [Fact]
    public async Task SoftDeletedAttempt_IsExcluded()
    {
        await Clamp(ApiEventKind.AutoClampEngaged, "s1", From.AddHours(1));

        using (var db = _factory.Create("m"))
        {
            db.Remove(db.AutoClampAttempts.Single());
            db.SaveChanges();
        }

        Assert.Empty((await _store.GetHeadFixationSourceAsync("m", From, To)).Attempts);
    }

    [Fact]
    public async Task Trials_AreWindowedOnStartedAt_AndNeedAStart()
    {
        await Trial(ApiEventKind.TrialStarted, "s1", 1, From);
        await Trial(ApiEventKind.TrialCaptureEnded, "s1", 1, From.AddSeconds(4));
        await Trial(ApiEventKind.TrialEnded, "s1", 1, From.AddSeconds(20));
        await Trial(ApiEventKind.TrialStarted, "s1", 2, To);
        await Trial(ApiEventKind.TrialStarted, "s0", 9, From.AddSeconds(-1));
        await Trial(ApiEventKind.TrialCaptureEnded, "s2", 3, From.AddHours(1));

        var source = await _store.GetHeadFixationSourceAsync("m", From, To);

        var trial = Assert.Single(source.Trials);
        Assert.Equal("s1", trial.SessionId);
        Assert.Equal(1, trial.Identifier);
        Assert.Equal(From, trial.StartedAt);
        Assert.Equal(From.AddSeconds(4), trial.CaptureEndedAt);
        Assert.Equal(From.AddSeconds(20), trial.EndedAt);
    }

    public void Dispose()
    {
        _deviceFactory.Dispose();
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
        GC.SuppressFinalize(this);
    }
}
