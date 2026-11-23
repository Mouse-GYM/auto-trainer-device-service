using System.Text.Json;
using AutoTrainer.Api.ApiTypes;
using AutoTrainer.Api.CommandQueue;
using AutoTrainer.Api.Contracts;
using AutoTrainer.Api.Data.Stores;
using AutoTrainer.Api.Hub;
using AutoTrainer.Api.Models;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace AutoTrainer.Api.Tests.Models;

public class AutotrainerDeviceAutoClampEventTests
{
    private const string SessionA = "11111111-1111-4111-8111-111111111111";
    private const string SessionB = "22222222-2222-4222-8222-222222222222";

    private const double EventEpoch = 1_770_000_000;

    private static (AutotrainerDevice device, Mock<IMessageHub> clients, Mock<IAnimalDataStore> animalStore) Build()
    {
        var queue = new Mock<ICommandTaskQueue>();
        var clients = new Mock<IMessageHub>();
        var hub = new Mock<IHubContext<MessageHub, IMessageHub>>();
        var hubClients = new Mock<IHubClients<IMessageHub>>();
        hubClients.Setup(c => c.All).Returns(clients.Object);
        hub.Setup(h => h.Clients).Returns(hubClients.Object);

        var deviceStore = new Mock<IDeviceDataStore>();
        var animalStore = new Mock<IAnimalDataStore>();

        // Every animal selection refreshes the notes cache; an unstubbed Task<AnimalNotes> completes with null.
        deviceStore.Setup(s => s.GetAnimalNotesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(AnimalNotes.Empty);

        var device = new AutotrainerDevice(
            queue.Object, hub.Object, NullLogger<AutotrainerDevice>.Instance,
            deviceStore.Object, animalStore.Object);

        return (device, clients, animalStore);
    }

    private static async Task DrainAsync(AutotrainerDevice device)
    {
        // DeviceUpdateWorker isn't running in tests; execute the queued action(s) ourselves.
        while (device.UpdateReader.TryRead(out var action))
        {
            await action();
        }
    }

    private static ApiEvent Event(ApiEventKind kind, object? payload) => new()
    {
        Kind = kind,
        When = EventEpoch,
        Context = payload is null ? null : JsonSerializer.SerializeToElement(payload, JsonDefaults.CamelCase)
    };

    private static async Task RaiseAsync(AutotrainerDevice device, ApiEventKind kind, object? payload)
    {
        device.OnApiEvent(Event(kind, payload));
        await DrainAsync(device);
    }

    private static Task SelectAnimalAsync(AutotrainerDevice device) =>
        RaiseAsync(device, ApiEventKind.AnimalSelected, new ApiAnimalStatus { Identifier = "mouse-1" });

    private static Task StartedAsync(AutotrainerDevice device, string sessionId) =>
        RaiseAsync(device, ApiEventKind.SessionStarted, new ApiSessionStartedPayload { SessionId = sessionId });

    private static Task EndedAsync(AutotrainerDevice device, string sessionId) =>
        RaiseAsync(device, ApiEventKind.SessionEnded, new ApiSessionEndedPayload { SessionId = sessionId });

    // A status without an animal clears the selection, which would make every persistence assertion fail for the
    // wrong reason.
    private static ApiSystemStatus Status(string sessionId) => new()
    {
        Animal = new ApiAnimalStatus { Identifier = "mouse-1" },
        Project = new ApiProjectStatus { SessionId = sessionId }
    };

    private static Task StatusEventAsync(AutotrainerDevice device, string sessionId) =>
        RaiseAsync(device, ApiEventKind.SystemStatus, Status(sessionId));

    private static Task EngagedAsync(AutotrainerDevice device) =>
        RaiseAsync(device, ApiEventKind.AutoClampEngaged, new ApiIntensityPayload { Intensity = 100 });

    private static void VerifyEngaged(Mock<IAnimalDataStore> animalStore, string? sessionId) =>
        animalStore.Verify(s => s.ApplyAutoClampEventAsync("mouse-1", ApiEventKind.AutoClampEngaged,
            It.Is<AutoClampEventValues>(v => v.SessionId == sessionId), It.IsAny<CancellationToken>()), Times.Once);

    [Theory]
    [InlineData(ApiEventKind.AutoClampEngaged, 100.0)]
    [InlineData(ApiEventKind.AutoClampPreDisengage, 20.0)]
    [InlineData(ApiEventKind.AutoClampDisengaged, 63.0)]
    public async Task IntensityEvents_ForwardKindSessionTimeAndIntensity(ApiEventKind kind, double intensity)
    {
        var (device, _, animalStore) = Build();
        await SelectAnimalAsync(device);
        await StartedAsync(device, SessionA);

        await RaiseAsync(device, kind, new ApiIntensityPayload { Intensity = intensity });

        var expectedWhen = DateTimeOffset.FromUnixTimeSeconds((long)EventEpoch).UtcDateTime;
        animalStore.Verify(s => s.ApplyAutoClampEventAsync("mouse-1", kind,
            It.Is<AutoClampEventValues>(v => v.SessionId == SessionA && v.When == expectedWhen
                && v.Intensity == intensity && v.Frequency == null && v.Duration == null),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task PlayReleaseTone_ForwardsFrequencyAndDuration()
    {
        var (device, _, animalStore) = Build();
        await SelectAnimalAsync(device);
        await StartedAsync(device, SessionA);

        await RaiseAsync(device, ApiEventKind.AutoClampPlayReleaseTone,
            new ApiReleaseTonePayload { Frequency = 7000, Duration = 0.5 });

        animalStore.Verify(s => s.ApplyAutoClampEventAsync("mouse-1", ApiEventKind.AutoClampPlayReleaseTone,
            It.Is<AutoClampEventValues>(v => v.SessionId == SessionA && v.Frequency == 7000 && v.Duration == 0.5
                && v.Intensity == null),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task MissingPayload_StillRecordsTheEvent()
    {
        var (device, _, animalStore) = Build();
        await SelectAnimalAsync(device);

        await RaiseAsync(device, ApiEventKind.AutoClampDisengaged, null);

        animalStore.Verify(s => s.ApplyAutoClampEventAsync("mouse-1", ApiEventKind.AutoClampDisengaged,
            It.Is<AutoClampEventValues>(v => v.Intensity == null), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task NoAnimalSelected_DoesNotPersist_ButStillBroadcasts()
    {
        var (device, clients, animalStore) = Build();

        await EngagedAsync(device);

        animalStore.Verify(s => s.ApplyAutoClampEventAsync(It.IsAny<string>(), It.IsAny<ApiEventKind>(),
            It.IsAny<AutoClampEventValues>(), It.IsAny<CancellationToken>()), Times.Never);
        clients.Verify(c => c.EventReceived(It.Is<ApiEvent>(e => e.Kind == ApiEventKind.AutoClampEngaged)),
            Times.Once);
    }

    [Fact]
    public async Task Engaged_WithNoSessionKnown_PassesNullSession()
    {
        var (device, _, animalStore) = Build();
        await SelectAnimalAsync(device);

        await EngagedAsync(device);

        VerifyEngaged(animalStore, null);
    }

    [Fact]
    public async Task SessionStartedWithNoAnimalSelected_IsStillTracked()
    {
        var (device, _, animalStore) = Build();
        await StartedAsync(device, SessionA);
        await SelectAnimalAsync(device);

        await EngagedAsync(device);

        VerifyEngaged(animalStore, SessionA);
    }

    [Fact]
    public async Task NewSessionStarted_ReplacesTrackedSession()
    {
        var (device, _, animalStore) = Build();
        await SelectAnimalAsync(device);
        await StartedAsync(device, SessionA);
        await StartedAsync(device, SessionB);

        await EngagedAsync(device);

        VerifyEngaged(animalStore, SessionB);
    }

    [Fact]
    public async Task SessionEnded_ClearsTrackedSession()
    {
        var (device, _, animalStore) = Build();
        await SelectAnimalAsync(device);
        await StartedAsync(device, SessionA);
        await EndedAsync(device, SessionA);

        await EngagedAsync(device);

        VerifyEngaged(animalStore, null);
    }

    [Fact]
    public async Task SessionEndedForAnotherSession_KeepsTrackedSession()
    {
        var (device, _, animalStore) = Build();
        await SelectAnimalAsync(device);
        await StartedAsync(device, SessionB);
        await EndedAsync(device, SessionA);

        await EngagedAsync(device);

        VerifyEngaged(animalStore, SessionB);
    }

    [Fact]
    public async Task SystemStatus_SeedsSessionBeforeAnyLifecycleEvent()
    {
        var (device, _, animalStore) = Build();
        await StatusEventAsync(device, SessionA);

        await EngagedAsync(device);

        VerifyEngaged(animalStore, SessionA);
    }

    [Fact]
    public async Task GetStatusResponse_SeedsSession()
    {
        var (device, _, animalStore) = Build();

        var data = JsonSerializer.Deserialize<Dictionary<string, object>>(
            JsonSerializer.Serialize(Status(SessionA), JsonDefaults.CamelCase), JsonDefaults.CamelCase);
        device.OnCommandResponse(new ApiCommandRequestResponse(
            nonce: 1, command: ApiCommandKind.GetStatus, result: ApiCommandRequestResult.Success, data: data));
        await DrainAsync(device);

        await EngagedAsync(device);

        VerifyEngaged(animalStore, SessionA);
    }

    // project.session_id keeps an ended session's id, so a later snapshot must not bring it back.
    [Fact]
    public async Task SystemStatus_DoesNotBringBackAnEndedSession()
    {
        var (device, _, animalStore) = Build();
        await SelectAnimalAsync(device);
        await StartedAsync(device, SessionA);
        await EndedAsync(device, SessionA);
        await StatusEventAsync(device, SessionA);

        await EngagedAsync(device);

        VerifyEngaged(animalStore, null);
    }

    [Fact]
    public async Task SystemStatus_DoesNotOverrideLifecycleTracking()
    {
        var (device, _, animalStore) = Build();
        await SelectAnimalAsync(device);
        await StartedAsync(device, SessionB);
        await StatusEventAsync(device, SessionA);

        await EngagedAsync(device);

        VerifyEngaged(animalStore, SessionB);
    }

    [Fact]
    public async Task BlankStatusSessionId_DoesNotSeed()
    {
        var (device, _, animalStore) = Build();
        await StatusEventAsync(device, "");

        await EngagedAsync(device);

        VerifyEngaged(animalStore, null);
    }

    // The first heartbeat always resyncs (nothing seen yet), which re-arms seeding from the next snapshot.
    [Fact]
    public async Task HeartbeatResync_RearmsSeeding()
    {
        var (device, _, animalStore) = Build();
        await SelectAnimalAsync(device);
        await StartedAsync(device, SessionA);
        await EndedAsync(device, SessionA);

        device.OnHeartbeat(new ApiHeartBeat
        {
            Identifier = "d",
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
        });
        await DrainAsync(device);

        await StatusEventAsync(device, SessionB);

        await EngagedAsync(device);

        VerifyEngaged(animalStore, SessionB);
    }
}
