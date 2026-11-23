using AutoTrainer.Api.Jobs;
using Xunit;
using static AutoTrainer.Api.Tests.Jobs.JobTest;

namespace AutoTrainer.Api.Tests.Jobs;

public class JobScheduleFileTests
{
    private static readonly DateTime Now = Utc(2026, 1, 1);

    private static IReadOnlyDictionary<string, JobSchedule> Parse(string json) => JobScheduleFile.Parse(json, Now);

    private static string WithEntry(string entry) => $$"""{ "jobs": { "job-a": {{entry}} } }""";

    [Fact]
    public void Parse_ShippedShape_HasNoSchedules()
    {
        Assert.Empty(Parse("""{ "jobs": {} }"""));
    }

    [Fact]
    public void Parse_ValidEntry_IsParsed()
    {
        var schedules = Parse(WithEntry("""{ "cron": "0 2 * * *", "runAtStartup": true, "maxRunSeconds": 900 }"""));

        var schedule = Assert.Single(schedules).Value;
        Assert.Equal("0 2 * * *", schedule.CronText);
        Assert.Equal(Utc(2026, 1, 1, 2), schedule.Cron.GetNextOccurrence(Now));
        Assert.True(schedule.RunAtStartup);
        Assert.Equal(TimeSpan.FromMinutes(15), schedule.MaxRunDuration);
    }

    [Fact]
    public void Parse_TabSeparatedFields_AreAccepted()
    {
        var schedule = Parse(WithEntry("""{ "cron": "0\t2 * * *", "runAtStartup": false }"""))["job-a"];

        Assert.Equal(Utc(2026, 1, 1, 2), schedule.Cron.GetNextOccurrence(Now));
    }

    [Fact]
    public void Parse_MaxRunSecondsOmitted_MeansNoLimit()
    {
        var schedule = Parse(WithEntry("""{ "cron": "0 2 * * *", "runAtStartup": false }"""))["job-a"];

        Assert.Null(schedule.MaxRunDuration);
    }

    [Fact]
    public void Parse_MaxRunSecondsAtTheLimit_IsAccepted()
    {
        var schedule = Parse(WithEntry("""{ "cron": "0 2 * * *", "runAtStartup": false, "maxRunSeconds": 4233600 }"""))["job-a"];

        Assert.Equal(TimeSpan.FromSeconds(4_233_600), schedule.MaxRunDuration);
    }

    [Theory]
    [InlineData("""{ "jobs": { """)]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("""{ "jobs": null }""")]
    [InlineData("""{ "jobs": { "job-a": { "runAtStartup": false } } }""")]
    [InlineData("""{ "jobs": { "job-a": { "cron": "0 2 * * *" } } }""")]
    [InlineData("""{ "jobs": { "job-a": { "cron": null, "runAtStartup": false } } }""")]
    [InlineData("""{ "jobs": { "job-a": { "cron": "0 2 * * *", "runAtStatup": false } } }""")]
    [InlineData("""{ "jobs": { "job-a": { "Cron": "0 2 * * *", "runAtStartup": false } } }""")]
    [InlineData("""{ "jobs": { "job-a": { "cron": "0 2 * * *", "runAtStartup": false }, "job-a": { "cron": "0 3 * * *", "runAtStartup": false } } }""")]
    [InlineData("""{ "jobs": { "job-a": { "cron": "0 2 * * *", "runAtStartup": false, "maxRunSeconds": "90" } } }""")]
    public void Parse_InvalidDocument_Throws(string json)
    {
        var ex = Assert.Throws<JobScheduleException>(() => Parse(json));

        Assert.NotEmpty(ex.Problems);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("""{ "cron": "61 * * * *", "runAtStartup": false }""")]
    [InlineData("""{ "cron": "* * * * * *", "runAtStartup": false }""")]
    [InlineData("""{ "cron": "@every_second", "runAtStartup": false }""")]
    [InlineData("""{ "cron": "@daily", "runAtStartup": false }""")]
    [InlineData("""{ "cron": "H * * * *", "runAtStartup": false }""")]
    [InlineData("""{ "cron": "0 0 30 2 *", "runAtStartup": false }""")]
    [InlineData("""{ "cron": "0 2 * * *", "runAtStartup": false, "maxRunSeconds": 0 }""")]
    [InlineData("""{ "cron": "0 2 * * *", "runAtStartup": false, "maxRunSeconds": -5 }""")]
    [InlineData("""{ "cron": "0 2 * * *", "runAtStartup": false, "maxRunSeconds": 4233601 }""")]
    public void Parse_InvalidEntry_NamesTheJob(string entry)
    {
        var ex = Assert.Throws<JobScheduleException>(() => Parse(WithEntry(entry)));

        Assert.Contains("'job-a'", Assert.Single(ex.Problems), StringComparison.Ordinal);
    }

    [Fact]
    public void Parse_BlankJobName_Throws()
    {
        var ex = Assert.Throws<JobScheduleException>(
            () => Parse("""{ "jobs": { "": { "cron": "0 2 * * *", "runAtStartup": false } } }"""));

        Assert.Contains("blank", Assert.Single(ex.Problems), StringComparison.Ordinal);
    }

    [Fact]
    public void Parse_SeveralBadEntries_ReportsEveryProblem()
    {
        var json = """
            {
              "jobs": {
                "job-a": { "cron": "61 * * * *", "runAtStartup": false },
                "job-b": { "cron": "@daily", "runAtStartup": false },
                "job-c": { "cron": "0 2 * * *", "runAtStartup": false, "maxRunSeconds": 0 },
                "job-d": { "cron": "0 2 * * *", "runAtStartup": false }
              }
            }
            """;

        var ex = Assert.Throws<JobScheduleException>(() => Parse(json));

        Assert.Equal(3, ex.Problems.Count);
    }
}
