using Microsoft.Extensions.Logging;
using Xunit;
using static AutoTrainer.Api.Tests.Jobs.JobTest;

namespace AutoTrainer.Api.Tests.Jobs;

public class ScheduledJobWorkerTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    private static TaskCompletionSource NewGate() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task StopAsync(WorkerRig rig)
    {
        await rig.Worker.StopAsync(CancellationToken.None).WaitAsync(Wait);

        Assert.True(rig.Worker.ExecuteTask!.IsCompletedSuccessfully);
    }

    private static void AssertNoErrors(WorkerRig rig) =>
        Assert.DoesNotContain(rig.Log.Entries, e => e.Level >= LogLevel.Error);

    [Fact]
    public async Task WaitsInBoundedSlices_ThenRunsAtTheOccurrence()
    {
        using var rig = BuildWorker(At(2026, 1, 1, 1, 58, 30), Schedule("0 2 * * *"));
        rig.Clock.SetLocalTimeZone(TimeZoneInfo.CreateCustomTimeZone("UTC+5", TimeSpan.FromHours(5), "UTC+5", "UTC+5"));

        await rig.Worker.StartAsync(CancellationToken.None);

        Assert.Equal(TimeSpan.FromMinutes(1), await rig.Clock.NextTimerAsync());
        rig.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(TimeSpan.FromSeconds(30), await rig.Clock.NextTimerAsync());
        rig.Clock.Advance(TimeSpan.FromSeconds(30));

        var run = await rig.Probe.NextStartAsync();
        Assert.Equal(At(2026, 1, 1, 2), run.At);
        Assert.Equal(TimeSpan.FromMinutes(1), await rig.Clock.NextTimerAsync());

        rig.Log.Single(LogLevel.Information, "scheduled: cron '0 2 * * *'");
        rig.Log.Single(LogLevel.Information, "run started for occurrence 2026-01-01T02:00:00.0000000Z");
        rig.Log.Single(LogLevel.Information, "run completed in");
        rig.Log.Single(LogLevel.Information, "next occurrence 2026-01-02T02:00:00.0000000Z");

        await StopAsync(rig);
    }

    [Fact]
    public async Task RunAtStartup_RunsImmediately_ThenFollowsTheSchedule()
    {
        using var rig = BuildWorker(At(2026, 1, 1, 1), Schedule("0 2 * * *", runAtStartup: true));

        await rig.Worker.StartAsync(CancellationToken.None);

        var run = await rig.Probe.NextStartAsync();
        Assert.Equal(At(2026, 1, 1, 1), run.At);
        Assert.Equal(TimeSpan.FromMinutes(1), await rig.Clock.NextTimerAsync());
        rig.Log.Single(LogLevel.Information, "startup run started");

        await StopAsync(rig);
    }

    [Fact]
    public async Task StartAsync_DoesNotWaitForTheStartupRun()
    {
        using var rig = BuildWorker(At(2026, 1, 1, 1), Schedule("0 2 * * *", runAtStartup: true));
        var gate = NewGate();
        rig.Probe.Behavior = ct => gate.Task.WaitAsync(ct);

        await rig.Worker.StartAsync(CancellationToken.None).WaitAsync(Wait);
        await rig.Probe.NextStartAsync();
        Assert.Equal(1, rig.Probe.Active);

        await StopAsync(rig);

        rig.Log.Single(LogLevel.Information, "canceled by shutdown");
        AssertNoErrors(rig);
    }

    [Fact]
    public async Task EachRun_GetsAFreshScope()
    {
        using var rig = BuildWorker(At(2026, 1, 1, 12, 0, 30), Schedule("* * * * *"));

        await rig.Worker.StartAsync(CancellationToken.None);

        Assert.Equal(TimeSpan.FromSeconds(30), await rig.Clock.NextTimerAsync());
        rig.Clock.Advance(TimeSpan.FromSeconds(30));
        var first = await rig.Probe.NextStartAsync();

        Assert.Equal(TimeSpan.FromMinutes(1), await rig.Clock.NextTimerAsync());
        rig.Clock.Advance(TimeSpan.FromMinutes(1));
        var second = await rig.Probe.NextStartAsync();

        Assert.NotSame(first.Marker, second.Marker);
        Assert.True(first.Marker.IsDisposed);

        await StopAsync(rig);
    }

    [Fact]
    public async Task FailingRun_IsLogged_AndTheNextOccurrenceStillRuns()
    {
        using var rig = BuildWorker(At(2026, 1, 1, 12, 0, 30), Schedule("* * * * *"));
        var calls = 0;
        rig.Probe.Behavior = _ => Interlocked.Increment(ref calls) == 1
            ? Task.FromException(new InvalidOperationException("boom"))
            : Task.CompletedTask;

        await rig.Worker.StartAsync(CancellationToken.None);

        Assert.Equal(TimeSpan.FromSeconds(30), await rig.Clock.NextTimerAsync());
        rig.Clock.Advance(TimeSpan.FromSeconds(30));
        await rig.Probe.NextStartAsync();
        Assert.Equal(TimeSpan.FromMinutes(1), await rig.Clock.NextTimerAsync());

        rig.Log.Single(LogLevel.Error, "Job probe run failed");

        rig.Clock.Advance(TimeSpan.FromMinutes(1));
        await rig.Probe.NextStartAsync();
        Assert.False(rig.Worker.ExecuteTask!.IsCompleted);

        await StopAsync(rig);
    }

    [Fact]
    public async Task UnresolvableJob_IsLoggedAsAFailedRun_AndTheLoopContinues()
    {
        using var rig = BuildWorker(At(2026, 1, 1, 12, 0, 30), Schedule("* * * * *"), registerMarker: false);

        await rig.Worker.StartAsync(CancellationToken.None);

        Assert.Equal(TimeSpan.FromSeconds(30), await rig.Clock.NextTimerAsync());
        rig.Clock.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(TimeSpan.FromMinutes(1), await rig.Clock.NextTimerAsync());

        rig.Log.Single(LogLevel.Error, "Job probe run failed");
        Assert.Equal(0, rig.Probe.Runs);

        await StopAsync(rig);
    }

    [Fact]
    public async Task OverrunningRun_SkipsOccurrences_AndSchedulesFromItsFinish()
    {
        using var rig = BuildWorker(At(2026, 1, 1, 12, 0, 30), Schedule("* * * * *"));
        var gate = NewGate();
        rig.Probe.Behavior = _ => gate.Task;

        await rig.Worker.StartAsync(CancellationToken.None);

        Assert.Equal(TimeSpan.FromSeconds(30), await rig.Clock.NextTimerAsync());
        rig.Clock.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(At(2026, 1, 1, 12, 1), (await rig.Probe.NextStartAsync()).At);

        rig.Clock.Advance(TimeSpan.FromMinutes(3.5));
        Assert.False(rig.Clock.TryTakeTimer(out _));
        Assert.Equal(1, rig.Probe.Runs);

        gate.SetResult();
        Assert.Equal(TimeSpan.FromSeconds(30), await rig.Clock.NextTimerAsync());
        rig.Clock.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(At(2026, 1, 1, 12, 5), (await rig.Probe.NextStartAsync()).At);
        Assert.Equal(1, rig.Probe.MaxConcurrent);

        await StopAsync(rig);
    }

    [Fact]
    public async Task RunPastItsTimeLimit_IsCanceledAndLogged()
    {
        using var rig = BuildWorker(At(2026, 1, 1, 1, 59, 30), Schedule("0 2 * * *", maxRun: TimeSpan.FromMinutes(5)));
        var gate = NewGate();
        rig.Probe.Behavior = ct => gate.Task.WaitAsync(ct);

        await rig.Worker.StartAsync(CancellationToken.None);

        Assert.Equal(TimeSpan.FromSeconds(30), await rig.Clock.NextTimerAsync());
        rig.Clock.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(TimeSpan.FromMinutes(5), await rig.Clock.NextTimerAsync());
        await rig.Probe.NextStartAsync();

        rig.Clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(TimeSpan.FromMinutes(1), await rig.Clock.NextTimerAsync());

        var messages = rig.Log.Entries.Select(e => e.Message).ToList();
        var reached = messages.FindIndex(m => m.Contains("reached its maximum run duration", StringComparison.Ordinal));
        var ended = messages.FindIndex(m => m.Contains("ended by its maximum run duration", StringComparison.Ordinal));
        var next = messages.FindIndex(m => m.Contains("next occurrence 2026-01-02T02:00:00.0000000Z", StringComparison.Ordinal));

        rig.Log.Single(LogLevel.Warning, "reached its maximum run duration");
        rig.Log.Single(LogLevel.Warning, "ended by its maximum run duration");
        Assert.True(reached < ended && ended < next, string.Join(Environment.NewLine, messages));

        await StopAsync(rig);
    }

    [Fact]
    public async Task RunIgnoringItsToken_IsNotAbandoned()
    {
        using var rig = BuildWorker(At(2026, 1, 1, 1, 59, 30), Schedule("0 2 * * *", maxRun: TimeSpan.FromMinutes(5)));
        var gate = NewGate();
        rig.Probe.Behavior = _ => gate.Task;

        await rig.Worker.StartAsync(CancellationToken.None);

        Assert.Equal(TimeSpan.FromSeconds(30), await rig.Clock.NextTimerAsync());
        rig.Clock.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(TimeSpan.FromMinutes(5), await rig.Clock.NextTimerAsync());
        await rig.Probe.NextStartAsync();

        rig.Clock.Advance(TimeSpan.FromMinutes(5));
        rig.Log.Single(LogLevel.Warning, "reached its maximum run duration");
        Assert.False(rig.Clock.TryTakeTimer(out _));
        Assert.Equal(1, rig.Probe.Runs);

        gate.SetResult();
        Assert.Equal(TimeSpan.FromMinutes(1), await rig.Clock.NextTimerAsync());
        rig.Log.Single(LogLevel.Information, "run completed");

        await StopAsync(rig);
    }

    [Fact]
    public async Task ShutdownWhileSleeping_EndsCleanly()
    {
        using var rig = BuildWorker(At(2026, 1, 1, 1), Schedule("0 2 * * *"));

        await rig.Worker.StartAsync(CancellationToken.None);
        await rig.Clock.NextTimerAsync();

        await StopAsync(rig);

        rig.Log.Single(LogLevel.Information, "Job probe stopped");
        AssertNoErrors(rig);
    }

    [Fact]
    public async Task LargeForwardClockJumpPastAnOccurrence_SkipsIt()
    {
        using var rig = BuildWorker(At(2026, 1, 1, 1, 59, 30), Schedule("0 2 * * *"));

        await rig.Worker.StartAsync(CancellationToken.None);

        Assert.Equal(TimeSpan.FromSeconds(30), await rig.Clock.NextTimerAsync());
        rig.Clock.AdjustTime(rig.Clock.GetUtcNow() + TimeSpan.FromHours(3));
        rig.Clock.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(TimeSpan.FromMinutes(1), await rig.Clock.NextTimerAsync());

        rig.Log.Single(LogLevel.Warning, "skipped occurrence 2026-01-01T02:00:00.0000000Z");
        rig.Log.Single(LogLevel.Information, "next occurrence 2026-01-02T02:00:00.0000000Z");
        Assert.Equal(0, rig.Probe.Runs);

        await StopAsync(rig);
    }

    [Fact]
    public async Task SmallForwardClockJumpPastAnOccurrence_StillRunsIt()
    {
        using var rig = BuildWorker(At(2026, 1, 1, 1, 59, 30), Schedule("0 2 * * *"));

        await rig.Worker.StartAsync(CancellationToken.None);

        Assert.Equal(TimeSpan.FromSeconds(30), await rig.Clock.NextTimerAsync());
        rig.Clock.AdjustTime(rig.Clock.GetUtcNow() + TimeSpan.FromSeconds(45));
        rig.Clock.Advance(TimeSpan.FromSeconds(30));

        Assert.Equal(At(2026, 1, 1, 2, 0, 45), (await rig.Probe.NextStartAsync()).At);

        await StopAsync(rig);
    }

    [Fact]
    public async Task BackwardClockJump_ReschedulesFromTheCorrectedClock()
    {
        using var rig = BuildWorker(At(2029, 1, 1, 3), Schedule("0 2 * * *"));

        await rig.Worker.StartAsync(CancellationToken.None);

        Assert.Equal(TimeSpan.FromMinutes(1), await rig.Clock.NextTimerAsync());
        rig.Clock.AdjustTime(At(2026, 1, 1, 1, 58));
        rig.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(TimeSpan.FromMinutes(1), await rig.Clock.NextTimerAsync());

        rig.Log.Single(LogLevel.Information, "wall clock moved backward");
        rig.Log.Single(LogLevel.Information, "next occurrence 2026-01-01T02:00:00.0000000Z");

        rig.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(At(2026, 1, 1, 2), (await rig.Probe.NextStartAsync()).At);

        await StopAsync(rig);
    }

    [Fact]
    public async Task MissingSchedule_LogsAndStops()
    {
        using var rig = BuildWorker(At(2026, 1, 1, 1), schedule: null);

        await rig.Worker.StartAsync(CancellationToken.None);
        await rig.Worker.ExecuteTask!.WaitAsync(Wait);

        Assert.True(rig.Worker.ExecuteTask.IsCompletedSuccessfully);
        rig.Log.Single(LogLevel.Error, "has no schedule");
    }
}
