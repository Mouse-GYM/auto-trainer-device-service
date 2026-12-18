using System.Text.Json;
using AutoTrainer.Api.ApiTypes;
using AutoTrainer.Api.CommandQueue;
using AutoTrainer.Api.Data;
using AutoTrainer.Api.Data.Stores;
using AutoTrainer.Api.Hub;
using AutoTrainer.Api.Models;
using Microsoft.AspNetCore.SignalR;
using Moq;
using Xunit;

namespace AutoTrainer.Api.Tests.Models;

// The recording context commits at the same points as the model it mirrors, so a model update that fails part-way
// leaves the two in agreement.
public class AutotrainerDeviceRecordingContextTests
{
    private const string Session = "99999999-9999-4999-8999-999999999999";

    private static (AutotrainerDevice device, Mock<IMessageHub> clients, Mock<IAnimalDataStore> animalStore) Build()
    {
        var clients = new Mock<IMessageHub>();
        var hub = new Mock<IHubContext<MessageHub, IMessageHub>>();
        var hubClients = new Mock<IHubClients<IMessageHub>>();
        hubClients.Setup(c => c.All).Returns(clients.Object);
        hub.Setup(h => h.Clients).Returns(hubClients.Object);

        var deviceStore = new Mock<IDeviceDataStore>();
        deviceStore.Setup(s => s.GetAnimalNotesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(AnimalNotes.Empty);
        var animalStore = new Mock<IAnimalDataStore>();

        return (TestDevices.Create(new Mock<ICommandTaskQueue>().Object, hub.Object, deviceStore.Object,
            animalStore.Object), clients, animalStore);
    }

    private static async Task RaiseAsync(AutotrainerDevice device, ApiEventKind kind, object? payload)
    {
        device.OnApiEvent(new ApiEvent
        {
            Kind = kind,
            When = 1_770_000_000,
            Index = (ulong)TestEvents.Next().EventIndex,
            Context = payload is null ? null : JsonSerializer.SerializeToElement(payload, JsonDefaults.CamelCase)
        });
        await DrainAsync(device);
    }

    private static async Task DrainAsync(AutotrainerDevice device)
    {
        while (device.UpdateReader.TryRead(out var action))
        {
            try
            {
                await action();
            }
            catch (InvalidOperationException)
            {
                // A failing hub call; DeviceUpdateWorker logs it and moves on to the next action.
            }
        }
    }

    private static ApiSystemStatus Status() => new()
    {
        Animal = new ApiAnimalStatus { Identifier = "mouse-2" },
        Project = new ApiProjectStatus { SessionId = Session, DayPath = "/data/20261103/agx002" }
    };

    private static void VerifyContext(Mock<IAnimalDataStore> store, string animal, DateOnly? day, string? session)
    {
        store.Verify(s => s.ApplyReachCountChangeAsync(animal, ReachCountScope.Day, ReachCountField.Reaches, 1, day,
            It.IsAny<EventIdentity>(), It.IsAny<CancellationToken>()), Times.Once);
        store.Verify(s => s.ApplyAutoClampEventAsync(animal, ApiEventKind.AutoClampEngaged,
            It.Is<AutoClampEventValues>(v => v.SessionId == session), It.IsAny<CancellationToken>()), Times.Once);
    }

    private static async Task RaiseProbesAsync(AutotrainerDevice device)
    {
        await RaiseAsync(device, ApiEventKind.DayReachCountChanged, new ApiCountChangePayload { Count = 1 });
        await RaiseAsync(device, ApiEventKind.AutoClampEngaged, null);
    }

    [Fact]
    public async Task AnimalSelection_IsCommittedBeforeTheBroadcast()
    {
        var (device, clients, animalStore) = Build();
        await RaiseAsync(device, ApiEventKind.AnimalSelected, new ApiAnimalStatus { Identifier = "mouse-1" });
        clients.Setup(c => c.AnimalChanged(It.Is<Animal?>(a => a != null && a.Identifier == "mouse-2")))
            .Throws(new InvalidOperationException("hub down"));

        await RaiseAsync(device, ApiEventKind.AnimalSelected, new ApiAnimalStatus { Identifier = "mouse-2" });
        await RaiseAsync(device, ApiEventKind.SessionStarted, new ApiSessionStartedPayload { SessionId = Session });

        animalStore.Verify(s => s.ApplySessionStartedAsync("mouse-2", Session, It.IsAny<DateTime>(), It.IsAny<bool>(),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Status_ThrowingBeforeTheCommitPoints_AppliesNoneOfThem()
    {
        var (device, clients, animalStore) = Build();
        await RaiseAsync(device, ApiEventKind.AnimalSelected, new ApiAnimalStatus { Identifier = "mouse-1" });
        clients.Setup(c => c.ApplicationModeChanged(It.IsAny<ApiApplicationMode>()))
            .Throws(new InvalidOperationException("hub down"));

        await RaiseAsync(device, ApiEventKind.SystemStatus, Status());
        await RaiseProbesAsync(device);

        VerifyContext(animalStore, "mouse-1", null, null);
    }

    [Fact]
    public async Task Status_ThrowingAfterTheCommitPoints_AppliesAllOfThem()
    {
        var (device, clients, animalStore) = Build();
        await RaiseAsync(device, ApiEventKind.AnimalSelected, new ApiAnimalStatus { Identifier = "mouse-1" });
        clients.Setup(c => c.AlarmsChanged(It.IsAny<List<Alarm>>())).Throws(new InvalidOperationException("hub down"));

        await RaiseAsync(device, ApiEventKind.SystemStatus, Status());
        await RaiseProbesAsync(device);

        VerifyContext(animalStore, "mouse-2", new DateOnly(2026, 11, 3), Session);
    }

    private static ApiSystemStatus AutoClampStatus(bool enabled) => new()
    {
        Animal = new ApiAnimalStatus { Identifier = "mouse-1" },
        Behavior = new ApiBehaviorStatus { IsAutoClampEnabled = enabled }
    };

    private static async Task RaiseTrialAsync(AutotrainerDevice device, int trial)
    {
        await RaiseAsync(device, ApiEventKind.TrialStarted,
            new ApiTrialStartedPayload { SessionId = Session, TrialId = trial });
        await RaiseAsync(device, ApiEventKind.TrialCaptureEnded,
            new ApiSessionTrialPayload { SessionId = Session, TrialId = trial });
    }

    private static void VerifyTrialState(Mock<IAnimalDataStore> store, int trial, bool? enabled) =>
        store.Verify(s => s.ApplyTrialEventAsync("mouse-1", ApiEventKind.TrialCaptureEnded,
            It.Is<TrialEventValues>(v => v.TrialId == trial && v.AutoClampEnabled == enabled),
            It.IsAny<CancellationToken>()), Times.Once);

    private static Task RespondAsync(AutotrainerDevice device, ApiCommandKind command, object data)
    {
        device.OnCommandResponse(new ApiCommandRequestResponse(1, command, ApiCommandRequestResult.Success,
            JsonSerializer.Deserialize<Dictionary<string, object>>(
                JsonSerializer.Serialize(data, JsonDefaults.CamelCase), JsonDefaults.CamelCase)!));
        return DrainAsync(device);
    }

    [Fact]
    public async Task TrialState_ComesFromStatusAndSettingEvents()
    {
        var (device, _, animalStore) = Build();

        await RaiseAsync(device, ApiEventKind.SystemStatus, AutoClampStatus(false));
        await RaiseTrialAsync(device, 1);
        await RaiseAsync(device, ApiEventKind.AutoClampEnabledChanged, new ApiIsEnabledPayload { IsEnabled = true });
        await RaiseTrialAsync(device, 2);

        VerifyTrialState(animalStore, 1, false);
        VerifyTrialState(animalStore, 2, true);
    }

    [Fact]
    public async Task TrialState_IgnoresCommandResponses()
    {
        var (device, _, animalStore) = Build();
        await RaiseAsync(device, ApiEventKind.AnimalSelected, new ApiAnimalStatus { Identifier = "mouse-1" });

        await RespondAsync(device, ApiCommandKind.GetStatus, AutoClampStatus(true));
        await RespondAsync(device, ApiCommandKind.SetAutoClampEnabled, new ApiEnabledPayload { Enabled = true });
        Assert.True(device.Behavior.IsAutoClampEnabled);
        await RaiseTrialAsync(device, 1);

        VerifyTrialState(animalStore, 1, null);
    }

    [Theory]
    [InlineData(ApiEventKind.ApplicationLaunched)]
    [InlineData(ApiEventKind.ApplicationTerminating)]
    public async Task TrialState_IsUnknownAfterAProducerRestart(ApiEventKind kind)
    {
        var (device, _, animalStore) = Build();
        await RaiseAsync(device, ApiEventKind.SystemStatus, AutoClampStatus(true));

        await RaiseAsync(device, kind, null);
        await RaiseTrialAsync(device, 1);

        VerifyTrialState(animalStore, 1, null);
    }

    [Fact]
    public async Task TrialState_IsUnknownAfterAHeartbeatGap_UntilTheNextReport()
    {
        var (device, _, animalStore) = Build();
        await RaiseAsync(device, ApiEventKind.SystemStatus, AutoClampStatus(true));

        device.OnHeartbeat(new ApiHeartBeat { Timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds() });
        await DrainAsync(device);
        await RaiseTrialAsync(device, 1);

        // The next heartbeat follows no gap.
        await RaiseAsync(device, ApiEventKind.SystemStatus, AutoClampStatus(true));
        device.OnHeartbeat(new ApiHeartBeat { Timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds() });
        await DrainAsync(device);
        await RaiseTrialAsync(device, 2);

        VerifyTrialState(animalStore, 1, null);
        VerifyTrialState(animalStore, 2, true);
    }

    [Fact]
    public async Task TrialState_SurvivesAFailingBroadcast()
    {
        var (device, clients, animalStore) = Build();
        await RaiseAsync(device, ApiEventKind.AnimalSelected, new ApiAnimalStatus { Identifier = "mouse-1" });
        clients.Setup(c => c.ApplicationModeChanged(It.IsAny<ApiApplicationMode>()))
            .Throws(new InvalidOperationException("hub down"));
        clients.Setup(c => c.BehaviorChanged(It.IsAny<Behavior>())).Throws(new InvalidOperationException("hub down"));

        await RaiseAsync(device, ApiEventKind.SystemStatus, AutoClampStatus(false));
        await RaiseTrialAsync(device, 1);
        await RaiseAsync(device, ApiEventKind.AutoClampEnabledChanged, new ApiIsEnabledPayload { IsEnabled = true });
        await RaiseTrialAsync(device, 2);

        VerifyTrialState(animalStore, 1, false);
        VerifyTrialState(animalStore, 2, true);
    }

    [Fact]
    public async Task GetStatusResponse_RoutesTheNextSessionEventToItsAnimal()
    {
        var (device, _, animalStore) = Build();
        var data = JsonSerializer.Deserialize<Dictionary<string, object>>(
            JsonSerializer.Serialize(Status(), JsonDefaults.CamelCase), JsonDefaults.CamelCase)!;

        device.OnCommandResponse(new ApiCommandRequestResponse(1, ApiCommandKind.GetStatus,
            ApiCommandRequestResult.Success, data));
        await RaiseAsync(device, ApiEventKind.SessionStarted, new ApiSessionStartedPayload { SessionId = Session });

        animalStore.Verify(s => s.ApplySessionStartedAsync("mouse-2", Session, It.IsAny<DateTime>(), It.IsAny<bool>(),
            It.IsAny<CancellationToken>()), Times.Once);
    }
}
