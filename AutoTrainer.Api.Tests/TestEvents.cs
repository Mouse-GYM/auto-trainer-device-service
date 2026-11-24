using AutoTrainer.Api.CommandQueue;
using AutoTrainer.Api.Data;
using AutoTrainer.Api.Data.Stores;
using AutoTrainer.Api.Hub;
using AutoTrainer.Api.Models;
using AutoTrainer.Api.Recording;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;

namespace AutoTrainer.Api.Tests;

internal static class TestEvents
{
    private static long s_index;

    // A distinct event identity per call, so tests that write several events never collide on identity.
    public static EventIdentity Next(DateTime when) =>
        new(EventTime.RoundToMilliseconds(when), Interlocked.Increment(ref s_index));

    public static EventIdentity Next() => Next(DateTime.UtcNow);
}

internal static class TestDevices
{
    // A device over the given stores with the real recorder, which forwards to the same stores.
    public static AutotrainerDevice Create(ICommandTaskQueue queue, IHubContext<MessageHub, IMessageHub> hub,
        IDeviceDataStore deviceStore, IAnimalDataStore animalStore, TimeProvider? time = null) =>
        new(queue, hub, NullLogger<AutotrainerDevice>.Instance, deviceStore, animalStore,
            new EventRecorder(animalStore, deviceStore, NullLogger<EventRecorder>.Instance), time ?? TimeProvider.System);
}
