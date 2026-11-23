using AutoTrainer.Api.Jobs;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using static AutoTrainer.Api.Tests.Jobs.JobTest;

namespace AutoTrainer.Api.Tests.Jobs;

public class ScheduledJobsTests
{
    private sealed class OtherJob : IScheduledJob
    {
        public Task RunAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private static StubJobScheduleSource Source(params string[] names) =>
        new([.. names.Select(n => (n, Schedule("0 2 * * *")))]);

    [Fact]
    public void ProductionRegistrations_MatchTheEmbeddedScheduleFile()
    {
        var services = new ServiceCollection();
        services.AddSingleton(TimeProvider.System);
        services.AddScheduledJobs();
        using var provider = services.BuildServiceProvider();

        Assert.Empty(ScheduledJobs.Validate(provider));
    }

    [Fact]
    public void AddScheduledJob_RegistersAWorkerAScopedJobAndARegistration()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(new FakeTimeProvider());
        services.AddSingleton<IJobScheduleSource>(Source("probe"));
        services.AddSingleton<JobProbe>();
        services.AddScoped<ScopedMarker>();
        services.AddScheduledJob<ProbeJob>("probe");
        using var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });

        Assert.IsType<ScheduledJobWorker<ProbeJob>>(Assert.Single(provider.GetServices<IHostedService>()));
        Assert.Equal(new ScheduledJobRegistration("probe", typeof(ProbeJob)),
            Assert.Single(provider.GetServices<ScheduledJobRegistration>()));

        using var scope = provider.CreateScope();
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<ProbeJob>());
    }

    [Fact]
    public void AddScheduledJob_BlankName_Throws()
    {
        Assert.ThrowsAny<ArgumentException>(() => new ServiceCollection().AddScheduledJob<ProbeJob>(" "));
    }

    [Fact]
    public void Validate_MatchingRegistrationsAndSchedules_HasNoProblems()
    {
        var problems = ScheduledJobs.Validate(Source("a", "b"),
            [new("a", typeof(ProbeJob)), new("b", typeof(OtherJob))]);

        Assert.Empty(problems);
    }

    [Fact]
    public void Validate_RegisteredJobWithoutSchedule_IsReported()
    {
        var problems = ScheduledJobs.Validate(Source(), [new("a", typeof(ProbeJob))]);

        Assert.Equal(["Job 'a' is registered but has no schedule"], problems);
    }

    [Fact]
    public void Validate_ScheduleWithoutJob_IsReported()
    {
        var problems = ScheduledJobs.Validate(Source("x"), []);

        Assert.Equal(["Schedule 'x' does not match any registered job"], problems);
    }

    [Fact]
    public void Validate_NameRegisteredTwice_IsReported()
    {
        var problems = ScheduledJobs.Validate(Source("a"),
            [new("a", typeof(ProbeJob)), new("a", typeof(OtherJob))]);

        Assert.Equal(["Job 'a' is registered more than once"], problems);
    }

    [Fact]
    public void Validate_JobTypeRegisteredTwice_IsReported()
    {
        var problems = ScheduledJobs.Validate(Source("a", "b"),
            [new("a", typeof(ProbeJob)), new("b", typeof(ProbeJob))]);

        Assert.Equal([$"Job type {typeof(ProbeJob).FullName} is registered more than once, as 'a', 'b'"], problems);
    }

    [Fact]
    public void Validate_InvalidSource_ReportsOnlyItsProblems()
    {
        var problems = ScheduledJobs.Validate(new StubJobScheduleSource(new JobScheduleException(["bad"])),
            [new("a", typeof(ProbeJob))]);

        Assert.Equal(["bad"], problems);
    }
}
