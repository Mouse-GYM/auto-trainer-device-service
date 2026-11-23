namespace AutoTrainer.Api.Jobs;

internal sealed class EmbeddedJobScheduleSource(TimeProvider time) : IJobScheduleSource
{
    // Must match the LogicalName in AutoTrainer.Api.csproj.
    internal const string ResourceName = "AutoTrainer.Api.Jobs.job-schedules.json";

    private readonly Lazy<IReadOnlyDictionary<string, JobSchedule>> _schedules = new(() => Load(time));

    public IReadOnlyDictionary<string, JobSchedule> GetSchedules() => _schedules.Value;

    private static IReadOnlyDictionary<string, JobSchedule> Load(TimeProvider time)
    {
        using var stream = typeof(EmbeddedJobScheduleSource).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new JobScheduleException([$"The embedded resource '{ResourceName}' is missing"]);
        using var reader = new StreamReader(stream);

        return JobScheduleFile.Parse(reader.ReadToEnd(), time.GetUtcNow().UtcDateTime);
    }
}
