namespace AutoTrainer.Api.Jobs;

public interface IJobScheduleSource
{
    // Throws JobScheduleException when the source is invalid.
    IReadOnlyDictionary<string, JobSchedule> GetSchedules();
}
