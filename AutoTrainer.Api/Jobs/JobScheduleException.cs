namespace AutoTrainer.Api.Jobs;

public sealed class JobScheduleException(IReadOnlyList<string> problems) : Exception(string.Join("; ", problems))
{
    public IReadOnlyList<string> Problems { get; } = problems;
}
