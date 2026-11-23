namespace AutoTrainer.Api.Jobs;

public sealed record JobSchedule(string CronText, CronExpression Cron, bool RunAtStartup, TimeSpan? MaxRunDuration);
