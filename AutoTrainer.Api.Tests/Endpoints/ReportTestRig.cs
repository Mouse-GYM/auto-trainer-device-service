using System.Text.Json;
using AutoTrainer.Api.ApiTypes;
using AutoTrainer.Api.CommandQueue;
using AutoTrainer.Api.Contracts;
using AutoTrainer.Api.Data;
using AutoTrainer.Api.Data.Stores;
using AutoTrainer.Api.Endpoints;
using AutoTrainer.Api.Hub;
using AutoTrainer.Api.Models;
using AutoTrainer.Api.Options;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Xunit;

namespace AutoTrainer.Api.Tests.Endpoints;

// Real stores over a temp directory, a device wired to them, and a fake clock in a chosen zone: everything the
// head-fixation report handler binds.
internal sealed class ReportTestRig : IDisposable
{
    public static readonly TimeZoneInfo UtcMinus7 =
        TimeZoneInfo.CreateCustomTimeZone("UTC-7", TimeSpan.FromHours(-7), "UTC-7", "UTC-7");

    private readonly string _root;
    private readonly TestDeviceDbContextFactory _deviceFactory;

    public ReportTestRig(TimeZoneInfo zone, DateTimeOffset? utcNow = null)
    {
        _root = Path.Combine(Path.GetTempPath(), "atreport-" + Guid.NewGuid().ToString("N"));
        Storage = new SqliteStorage(
            Microsoft.Extensions.Options.Options.Create(new DataOptions { SQLLiteLocation = _root }),
            NullLogger<SqliteStorage>.Instance);
        Storage.EnsureDirectories(out _);

        (_deviceFactory, DeviceStore) = TestDeviceStore.CreateMigrated();
        AnimalStore = new AnimalDataStore(new AnimalDbContextFactory(Storage), Storage, DeviceStore,
            NullLogger<AnimalDataStore>.Instance);

        Time = new FakeTimeProvider(utcNow ?? new DateTimeOffset(2026, 11, 20, 18, 0, 0, TimeSpan.Zero));
        Time.SetLocalTimeZone(zone);

        var hub = new Mock<IHubContext<MessageHub, IMessageHub>>();
        var hubClients = new Mock<IHubClients<IMessageHub>>();
        hubClients.Setup(c => c.All).Returns(new Mock<IMessageHub>().Object);
        hub.Setup(h => h.Clients).Returns(hubClients.Object);

        Device = TestDevices.Create(new Mock<ICommandTaskQueue>().Object, hub.Object, DeviceStore, AnimalStore,
            Time);
    }

    public SqliteStorage Storage { get; }
    public DeviceDataStore DeviceStore { get; }
    public AnimalDataStore AnimalStore { get; }
    public FakeTimeProvider Time { get; }
    public AutotrainerDevice Device { get; }

    public Task<IResult> GetAsync(DateOnly? start, DateOnly? end = null, string? animal = null) =>
        ReportEndpoints.GetHeadFixationReport(start, end, animal, Device, AnimalStore, DeviceStore, Storage, Time,
            CancellationToken.None);

    public async Task<HeadFixationReportDto> GetOkAsync(DateOnly? start, DateOnly? end = null, string? animal = null) =>
        Assert.IsType<Ok<HeadFixationReportDto>>(await GetAsync(start, end, animal)).Value!;

    public async Task RaiseAsync(ApiEventKind kind, object payload)
    {
        Device.OnApiEvent(new ApiEvent
        {
            Kind = kind,
            When = Time.GetUtcNow().ToUnixTimeSeconds(),
            Index = (ulong)TestEvents.Next().EventIndex,
            Context = JsonSerializer.SerializeToElement(payload, JsonDefaults.CamelCase)
        });

        // DeviceUpdateWorker isn't running in tests; execute the queued action(s) ourselves.
        while (Device.UpdateReader.TryRead(out var action))
            await action();
    }

    public Task SelectAsync(string identifier, string name) =>
        RaiseAsync(ApiEventKind.AnimalSelected, new ApiAnimalStatus { Identifier = identifier, Name = name });

    public Task ClampAsync(string animal, ApiEventKind kind, string? session, DateTime when, double? intensity = null) =>
        AnimalStore.ApplyAutoClampEventAsync(animal, kind,
            new AutoClampEventValues(session, TestEvents.Next(when)) { Intensity = intensity });

    public Task TrialAsync(string animal, ApiEventKind kind, string session, int trialId, DateTime when) =>
        AnimalStore.ApplyTrialEventAsync(animal, kind, new TrialEventValues(session, trialId, null, when));

    // A complete attempt in its own session: engaged, then pre-disengage (success) or not (failure), then disengaged.
    public async Task AttemptAsync(string animal, string session, DateTime engaged, DateTime? pre, DateTime disengaged)
    {
        await ClampAsync(animal, ApiEventKind.AutoClampEngaged, session, engaged, 100);
        if (pre is { } p)
            await ClampAsync(animal, ApiEventKind.AutoClampPreDisengage, session, p, 20);
        await ClampAsync(animal, ApiEventKind.AutoClampDisengaged, session, disengaged, 63);
    }

    public async Task CompleteTrialAsync(string animal, string session, int trialId, DateTime started,
        DateTime captureEnded, DateTime ended)
    {
        await TrialAsync(animal, ApiEventKind.TrialStarted, session, trialId, started);
        await TrialAsync(animal, ApiEventKind.TrialCaptureEnded, session, trialId, captureEnded);
        await TrialAsync(animal, ApiEventKind.TrialEnded, session, trialId, ended);
    }

    public void Dispose()
    {
        _deviceFactory.Dispose();
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
