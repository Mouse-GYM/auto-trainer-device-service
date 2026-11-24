using AutoTrainer.Api.EventFiles;

namespace AutoTrainer.Api.Jobs;

public static class ScheduledJobs
{
    // Program.cs and ScheduledJobsTests both call this, so a job registered here without an entry in
    // Jobs/job-schedules.json, or an entry without a job, fails the test suite before it fails a device.
    public static IServiceCollection AddScheduledJobs(this IServiceCollection services)
    {
        services.AddSingleton<IJobScheduleSource, EmbeddedJobScheduleSource>();
        services.AddScheduledJob<LoadEventsJob>(LoadEventsJob.Name);

        return services;
    }

    public static IServiceCollection AddScheduledJob<TJob>(this IServiceCollection services, string name)
        where TJob : class, IScheduledJob
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        services.AddSingleton(new ScheduledJobRegistration(name, typeof(TJob)));
        services.AddScoped<TJob>();
        services.AddHostedService(sp => ActivatorUtilities.CreateInstance<ScheduledJobWorker<TJob>>(sp, name));

        return services;
    }

    public static IReadOnlyList<string> Validate(IServiceProvider services) =>
        Validate(services.GetRequiredService<IJobScheduleSource>(), services.GetServices<ScheduledJobRegistration>());

    internal static IReadOnlyList<string> Validate(
        IJobScheduleSource source, IEnumerable<ScheduledJobRegistration> registrations)
    {
        IReadOnlyDictionary<string, JobSchedule> schedules;

        try
        {
            schedules = source.GetSchedules();
        }
        catch (JobScheduleException ex)
        {
            return ex.Problems;
        }

        var registered = registrations.ToList();
        var problems = new List<string>();

        foreach (var group in registered.GroupBy(r => r.Name, StringComparer.Ordinal).Where(g => g.Count() > 1))
            problems.Add($"Job '{group.Key}' is registered more than once");

        foreach (var group in registered.GroupBy(r => r.JobType).Where(g => g.Count() > 1))
        {
            var aliases = string.Join(", ", group.Select(r => $"'{r.Name}'"));
            problems.Add($"Job type {group.Key.FullName} is registered more than once, as {aliases}");
        }

        var names = registered.Select(r => r.Name).Distinct(StringComparer.Ordinal).ToList();

        foreach (var name in names.Where(n => !schedules.ContainsKey(n)).Order(StringComparer.Ordinal))
            problems.Add($"Job '{name}' is registered but has no schedule");

        foreach (var name in schedules.Keys.Where(k => !names.Contains(k, StringComparer.Ordinal)).Order(StringComparer.Ordinal))
            problems.Add($"Schedule '{name}' does not match any registered job");

        return problems;
    }
}
