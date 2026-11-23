namespace AutoTrainer.Api.Jobs;

// An instance is resolved from a new DI scope for each run. The token is canceled on shutdown and when the run
// exceeds its maximum run duration.
public interface IScheduledJob
{
    Task RunAsync(CancellationToken cancellationToken);
}
