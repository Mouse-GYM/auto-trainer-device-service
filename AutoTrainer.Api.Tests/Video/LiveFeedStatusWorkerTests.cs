using System.Collections.Concurrent;
using AutoTrainer.Api.Contracts;
using AutoTrainer.Api.Hub;
using AutoTrainer.Api.Options;
using AutoTrainer.Api.Video;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace AutoTrainer.Api.Tests.Video;

public class LiveFeedStatusWorkerTests
{
    private sealed class Rig : IDisposable
    {
        public required LiveFeedStatusWorker Worker { get; init; }
        public required LiveFeedPipeline Pipeline { get; init; }
        public required LiveFeedRegistry Registry { get; init; }
        public required ManualTimeProvider Time { get; init; }
        public required Mock<IMessageHub> All { get; init; }
        public BlockingCollection<LiveFeedStatusDto> Pushed { get; } = new();

        public void Dispose()
        {
            Worker.Dispose();
            Registry.Dispose();
        }
    }

    // The three-level hub mock chain NotesEndpointTests uses.
    private static Rig Build(Func<LiveFeedStatusDto, Task>? push = null)
    {
        var time = new ManualTimeProvider();
        var pipeline = new LiveFeedPipeline("cage", "Cage camera", new FakeFrameSource(), new FakeDecoder(),
            new WebRtcOptions { StaleAfterSeconds = 5 }, time, NullLogger<LiveFeedPipeline>.Instance);
        var registry = new LiveFeedRegistry([pipeline]);

        var all = new Mock<IMessageHub>();
        var hubClients = new Mock<IHubClients<IMessageHub>>();
        hubClients.Setup(c => c.All).Returns(all.Object);
        var hub = new Mock<IHubContext<MessageHub, IMessageHub>>();
        hub.Setup(h => h.Clients).Returns(hubClients.Object);

        var rig = new Rig
        {
            Worker = new LiveFeedStatusWorker(registry, hub.Object, NullLogger<LiveFeedStatusWorker>.Instance),
            Pipeline = pipeline,
            Registry = registry,
            Time = time,
            All = all
        };

        all.Setup(c => c.LiveFeedStatus(It.IsAny<LiveFeedStatusDto>()))
            .Returns<LiveFeedStatusDto>(s =>
            {
                var task = push?.Invoke(s) ?? Task.CompletedTask;
                rig.Pushed.Add(s);
                return task;
            });

        return rig;
    }

    private static LiveFeedStatusDto NextPush(Rig rig)
    {
        Assert.True(rig.Pushed.TryTake(out var status, TimeSpan.FromSeconds(10)), "nothing was pushed");
        return status;
    }

    // Subscription happens at the top of ExecuteAsync; wait for it so a raised transition is not missed.
    private static async Task StartAsync(Rig rig)
    {
        await rig.Worker.StartAsync(CancellationToken.None);
        rig.Pipeline.RecordSourceFrame();
        Assert.True(NextPush(rig).IsLive);
    }

    [Fact]
    public async Task StatusChanged_PushesThroughHubContext()
    {
        using var rig = Build();

        await StartAsync(rig);

        rig.All.Verify(c => c.LiveFeedStatus(It.Is<LiveFeedStatusDto>(s => s.FeedId == "cage" && s.IsLive)),
            Times.Once);
    }

    [Fact]
    public async Task Transitions_AreDeliveredInOrder()
    {
        using var rig = Build();
        await StartAsync(rig);
        rig.Pipeline.AddSubscriber("s1", new FakePeer());

        rig.Time.Advance(TimeSpan.FromSeconds(6));
        rig.Time.FireTimers();
        rig.Pipeline.RecordSourceFrame();
        rig.Time.Advance(TimeSpan.FromSeconds(6));
        rig.Time.FireTimers();

        Assert.Equal([false, true, false], new[] { NextPush(rig), NextPush(rig), NextPush(rig) }.Select(s => s.IsLive));
    }

    [Fact]
    public async Task PushThrows_SubscriptionSurvives()
    {
        var calls = 0;
        using var rig = Build(_ => Interlocked.Increment(ref calls) == 2
            ? Task.FromException(new InvalidOperationException("hub down"))
            : Task.CompletedTask);
        await StartAsync(rig);
        rig.Pipeline.AddSubscriber("s1", new FakePeer());

        rig.Time.Advance(TimeSpan.FromSeconds(6));
        rig.Time.FireTimers();
        Assert.False(NextPush(rig).IsLive);
        rig.Pipeline.RecordSourceFrame();

        Assert.True(NextPush(rig).IsLive);
    }

    [Fact]
    public async Task Shutdown_WithQueuedStatus_CompletesCleanly()
    {
        var inFlight = new TaskCompletionSource();
        var calls = 0;
        using var rig = Build(_ => Interlocked.Increment(ref calls) == 2 ? inFlight.Task : Task.CompletedTask);
        await StartAsync(rig);
        rig.Pipeline.AddSubscriber("s1", new FakePeer());

        rig.Time.Advance(TimeSpan.FromSeconds(6));
        rig.Time.FireTimers();
        NextPush(rig);
        rig.Pipeline.RecordSourceFrame();

        var stopping = rig.Worker.StopAsync(CancellationToken.None);
        inFlight.SetResult();
        await stopping.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(rig.Worker.ExecuteTask!.IsCompleted);
        var pushesAtStop = Volatile.Read(ref calls);

        // Unsubscribed: later transitions reach nobody.
        rig.Time.Advance(TimeSpan.FromSeconds(6));
        rig.Time.FireTimers();
        rig.Pipeline.RecordSourceFrame();
        await Task.Delay(50);
        Assert.Equal(pushesAtStop, Volatile.Read(ref calls));
    }
}
