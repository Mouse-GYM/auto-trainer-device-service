namespace AutoTrainer.Api.Jobs;

public sealed partial class ScheduledJobWorker<TJob>(
    string jobName,
    IJobScheduleSource schedules,
    IServiceScopeFactory scopeFactory,
    TimeProvider time,
    ILogger<ScheduledJobWorker<TJob>> logger) : BackgroundService
    where TJob : class, IScheduledJob
{
    private readonly ILogger<ScheduledJobWorker<TJob>> _logger = logger;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            if (!schedules.GetSchedules().TryGetValue(jobName, out var schedule))
            {
                LogScheduleMissing(jobName);
                return;
            }

            LogScheduleLoaded(jobName, schedule.CronText, schedule.RunAtStartup,
                schedule.MaxRunDuration?.ToString() ?? "none");

            var tracker = new OccurrenceTracker(schedule.Cron);

            if (schedule.RunAtStartup)
            {
                LogStartupRunStarted(jobName);
                await RunOnceAsync(schedule, stoppingToken);
            }

            tracker.ScheduleAfter(UtcNow());
            LogNext(tracker);

            while (true)
            {
                var now = UtcNow();
                var decision = tracker.Decide(now);

                switch (decision.Action)
                {
                    case WakeAction.Sleep:
                        if (decision.NextMovedEarlier)
                        {
                            LogClockMovedBackward(jobName);
                            LogNext(tracker);
                        }

                        await Task.Delay(decision.Delay, time, stoppingToken);
                        break;

                    case WakeAction.Run:
                        LogRunStarted(jobName, decision.Occurrence);
                        await RunOnceAsync(schedule, stoppingToken);
                        tracker.Completed(decision.Occurrence, UtcNow());
                        LogNext(tracker);
                        break;

                    case WakeAction.Skip:
                        LogOccurrenceMissed(jobName, decision.Occurrence, now - decision.Occurrence);
                        LogNext(tracker);
                        break;

                    case WakeAction.Exhausted:
                        LogNoMoreOccurrences(jobName);
                        return;
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown.
        }
        catch (Exception ex)
        {
            LogLoopFailed(ex, jobName);
        }
        finally
        {
            LogStopped(jobName);
        }
    }

    private async Task RunOnceAsync(JobSchedule schedule, CancellationToken stoppingToken)
    {
        var started = time.GetTimestamp();

        using var timeout = schedule.MaxRunDuration is { } limit ? new CancellationTokenSource(limit, time) : null;
        using var run = CancellationTokenSource.CreateLinkedTokenSource(
            stoppingToken, timeout?.Token ?? CancellationToken.None);
        // Registered after the linked source because callbacks run newest first. Otherwise a job that honors its
        // token can unwind inside the linked source's callback, and this registration is disposed before it runs.
        using var timeoutLog = (timeout?.Token ?? CancellationToken.None)
            .Register(() => LogRunTimeoutReached(jobName, schedule.MaxRunDuration!.Value));

        try
        {
            await using (var scope = scopeFactory.CreateAsyncScope())
            {
                await scope.ServiceProvider.GetRequiredService<TJob>().RunAsync(run.Token);
            }

            LogRunCompleted(jobName, time.GetElapsedTime(started));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            LogRunCanceledByShutdown(jobName, time.GetElapsedTime(started));
            throw;
        }
        catch (OperationCanceledException) when (timeout?.IsCancellationRequested == true)
        {
            LogRunTimedOut(jobName, time.GetElapsedTime(started));
        }
        catch (Exception ex)
        {
            LogRunFailed(ex, jobName, time.GetElapsedTime(started));
        }
    }

    private DateTime UtcNow() => time.GetUtcNow().UtcDateTime;

    private void LogNext(OccurrenceTracker tracker)
    {
        if (tracker.Next is { } next)
            LogNextOccurrence(jobName, next);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Job {job} scheduled: cron '{cron}' (UTC), run at startup {runAtStartup}, maximum run duration {maxRunDuration}")]
    private partial void LogScheduleLoaded(string job, string cron, bool runAtStartup, string maxRunDuration);

    [LoggerMessage(Level = LogLevel.Information, Message = "Job {job} next occurrence {next:O}")]
    private partial void LogNextOccurrence(string job, DateTime next);

    [LoggerMessage(Level = LogLevel.Information, Message = "Job {job} startup run started")]
    private partial void LogStartupRunStarted(string job);

    [LoggerMessage(Level = LogLevel.Information, Message = "Job {job} run started for occurrence {occurrence:O}")]
    private partial void LogRunStarted(string job, DateTime occurrence);

    [LoggerMessage(Level = LogLevel.Information, Message = "Job {job} run completed in {duration}")]
    private partial void LogRunCompleted(string job, TimeSpan duration);

    [LoggerMessage(Level = LogLevel.Error, Message = "Job {job} run failed after {duration}")]
    private partial void LogRunFailed(Exception ex, string job, TimeSpan duration);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Job {job} reached its maximum run duration of {limit}; cancellation requested")]
    private partial void LogRunTimeoutReached(string job, TimeSpan limit);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Job {job} run ended by its maximum run duration after {duration}")]
    private partial void LogRunTimedOut(string job, TimeSpan duration);

    [LoggerMessage(Level = LogLevel.Information, Message = "Job {job} run canceled by shutdown after {duration}")]
    private partial void LogRunCanceledByShutdown(string job, TimeSpan duration);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Job {job} skipped occurrence {occurrence:O}, reached {late} late after a forward clock jump or a stall")]
    private partial void LogOccurrenceMissed(string job, DateTime occurrence, TimeSpan late);

    [LoggerMessage(Level = LogLevel.Information, Message = "Job {job}: the wall clock moved backward; rescheduling from the corrected time")]
    private partial void LogClockMovedBackward(string job);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Job {job} has no further occurrences and will not run again")]
    private partial void LogNoMoreOccurrences(string job);

    [LoggerMessage(Level = LogLevel.Error, Message = "Job {job} has no schedule and will not run")]
    private partial void LogScheduleMissing(string job);

    [LoggerMessage(Level = LogLevel.Critical, Message = "Job {job} scheduler loop failed; the job will not run again until the service restarts")]
    private partial void LogLoopFailed(Exception ex, string job);

    [LoggerMessage(Level = LogLevel.Information, Message = "Job {job} stopped")]
    private partial void LogStopped(string job);
}
