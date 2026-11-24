using AutoTrainer.Api.Jobs;

namespace AutoTrainer.Api.EventFiles;

// Loads the previous device-local day every morning (see Jobs/job-schedules.json). Run hours after local midnight,
// so the new day's files can finish a session that ran across midnight.
public sealed partial class LoadEventsJob(IEventFileLoader loader, TimeProvider time, ILogger<LoadEventsJob> logger)
    : IScheduledJob
{
    public const string Name = "load-events";

    private const int ProblemsLogged = 20;

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var day = DateOnly.FromDateTime(time.GetLocalNow().DateTime).AddDays(-1);

        EventLoadResult result;
        try
        {
            result = await loader.LoadAsync(new EventLoadRequest(day), cancellationToken);
        }
        catch (EventLoadException ex)
        {
            // A day the device did not run, or a missing configuration, is not a job failure.
            LogLoadRefused(day, ex.Message);
            return;
        }

        LogLoadCompleted(day, result.Kinds.Values.Sum(k => k.Recorded), result.Kinds.Values.Sum(k => k.Skipped),
            result.Kinds.Values.Sum(k => k.Failed), result.Conflicts.Count, result.FilesRead.Count,
            string.Join(", ", result.MissingHours), string.Join(", ", result.UnclosedSessions), result.Problems.Count);

        foreach (var problem in result.Problems.Take(ProblemsLogged))
            LogProblem(problem.File, problem.Line, problem.Kind, problem.Message);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Event load for {day} did not run: {message}")]
    private partial void LogLoadRefused(DateOnly day, string message);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Event load for {day}: {recorded} recorded, {skipped} skipped, {failed} failed, {conflicts} conflicts; {files} files read; missing hours [{missingHours}]; unclosed sessions [{unclosed}]; {problems} problems.")]
    private partial void LogLoadCompleted(DateOnly day, int recorded, int skipped, int failed, int conflicts,
        int files, string missingHours, string unclosed, int problems);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Event load problem {file}:{line} ({kind}): {message}")]
    private partial void LogProblem(string file, int line, EventLoadProblemKind kind, string message);
}
