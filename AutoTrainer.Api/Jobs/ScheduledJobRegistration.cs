namespace AutoTrainer.Api.Jobs;

public sealed record ScheduledJobRegistration(string Name, Type JobType);
