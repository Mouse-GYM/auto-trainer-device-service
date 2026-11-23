using System.Threading.Channels;
using AutoTrainer.Api.Jobs;
using AutoTrainer.Api.Tests.Video;
using Cronos;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace AutoTrainer.Api.Tests.Jobs;

// A test may only Advance after the loop has armed its timer: a timer created after the advance never fires for
// it, so waiting on NextTimerAsync is the handshake. The time-limit CancellationTokenSource creates a timer too,
// at run start, before the job is invoked.
internal sealed class TimerSignalingTimeProvider(DateTimeOffset start) : FakeTimeProvider(start)
{
    private readonly Channel<TimeSpan> _timers = Channel.CreateUnbounded<TimeSpan>();

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = base.CreateTimer(callback, state, dueTime, period);
        _timers.Writer.TryWrite(dueTime);
        return timer;
    }

    public Task<TimeSpan> NextTimerAsync() => _timers.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));

    public bool TryTakeTimer(out TimeSpan dueTime) => _timers.Reader.TryRead(out dueTime);
}

internal sealed class ScopedMarker : IDisposable
{
    public bool IsDisposed { get; private set; }

    public void Dispose() => IsDisposed = true;
}

internal sealed record ProbeRun(DateTimeOffset At, ScopedMarker Marker);

internal sealed class JobProbe
{
    private readonly Channel<ProbeRun> _starts = Channel.CreateUnbounded<ProbeRun>();
    private int _runs;
    private int _active;
    private int _maxConcurrent;

    public int Runs => Volatile.Read(ref _runs);

    public int Active => Volatile.Read(ref _active);

    public int MaxConcurrent => Volatile.Read(ref _maxConcurrent);

    public Func<CancellationToken, Task> Behavior { get; set; } = _ => Task.CompletedTask;

    public Task<ProbeRun> NextStartAsync() => _starts.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));

    public void Started(ProbeRun run)
    {
        Interlocked.Increment(ref _runs);
        var active = Interlocked.Increment(ref _active);

        int seen;
        while (active > (seen = Volatile.Read(ref _maxConcurrent))
            && Interlocked.CompareExchange(ref _maxConcurrent, active, seen) != seen)
        {
        }

        _starts.Writer.TryWrite(run);
    }

    public void Finished() => Interlocked.Decrement(ref _active);
}

internal sealed class ProbeJob(JobProbe probe, ScopedMarker marker, TimeProvider time) : IScheduledJob
{
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        probe.Started(new ProbeRun(time.GetUtcNow(), marker));

        try
        {
            await probe.Behavior(cancellationToken);
        }
        finally
        {
            probe.Finished();
        }
    }
}

internal sealed class StubJobScheduleSource : IJobScheduleSource
{
    private readonly Dictionary<string, JobSchedule> _schedules = new(StringComparer.Ordinal);
    private readonly JobScheduleException? _error;

    public StubJobScheduleSource(params (string Name, JobSchedule Schedule)[] schedules)
    {
        foreach (var (name, schedule) in schedules)
            _schedules.Add(name, schedule);
    }

    public StubJobScheduleSource(JobScheduleException error) => _error = error;

    public IReadOnlyDictionary<string, JobSchedule> GetSchedules() => _error is null ? _schedules : throw _error;
}

internal sealed class WorkerRig : IDisposable
{
    private readonly ServiceProvider _provider;

    public WorkerRig(DateTimeOffset start, JobSchedule? schedule, bool registerMarker)
    {
        Clock = new TimerSignalingTimeProvider(start);
        Services = new ServiceCollection();
        Services.AddSingleton<TimeProvider>(Clock);
        Services.AddSingleton(Probe);
        Services.AddScoped<ProbeJob>();

        if (registerMarker)
            Services.AddScoped<ScopedMarker>();

        _provider = Services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

        var source = schedule is null ? new StubJobScheduleSource() : new StubJobScheduleSource(("probe", schedule));
        Worker = new ScheduledJobWorker<ProbeJob>("probe", source,
            _provider.GetRequiredService<IServiceScopeFactory>(), Clock, Log);
    }

    public TimerSignalingTimeProvider Clock { get; }

    public JobProbe Probe { get; } = new();

    public RecordingLogger<ScheduledJobWorker<ProbeJob>> Log { get; } = new();

    public ServiceCollection Services { get; }

    public ScheduledJobWorker<ProbeJob> Worker { get; }

    public void Dispose()
    {
        Worker.Dispose();
        _provider.Dispose();
    }
}

internal static class JobTest
{
    public static JobSchedule Schedule(string cron, bool runAtStartup = false, TimeSpan? maxRun = null) =>
        new(cron, CronExpression.Parse(cron), runAtStartup, maxRun);

    public static WorkerRig BuildWorker(DateTimeOffset start, JobSchedule? schedule, bool registerMarker = true) =>
        new(start, schedule, registerMarker);

    public static DateTime Utc(int year, int month, int day, int hour = 0, int minute = 0, int second = 0) =>
        new(year, month, day, hour, minute, second, DateTimeKind.Utc);

    public static DateTimeOffset At(int year, int month, int day, int hour = 0, int minute = 0, int second = 0) =>
        new(year, month, day, hour, minute, second, TimeSpan.Zero);
}
