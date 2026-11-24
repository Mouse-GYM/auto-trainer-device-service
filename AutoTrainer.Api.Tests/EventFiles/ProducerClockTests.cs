using AutoTrainer.Api.EventFiles;
using Xunit;

namespace AutoTrainer.Api.Tests.EventFiles;

public class ProducerClockTests
{
    private static readonly ProducerClock Clock = new(TimeZoneInfo.FindSystemTimeZoneById("America/Denver"));

    [Fact]
    public void OrdinaryTime_Converts()
    {
        Assert.True(Clock.TryToUtc(new DateTime(2026, 11, 11, 10, 0, 0), out var utc, out _, out _));
        Assert.Equal(new DateTime(2026, 11, 11, 17, 0, 0, DateTimeKind.Utc), utc);
    }

    [Fact]
    public void RepeatedFallBackHour_IsAnAmbiguousTimeProblem()
    {
        Assert.False(Clock.TryToUtc(new DateTime(2026, 11, 1, 1, 30, 0), out _, out var problem, out var ambiguous));
        Assert.True(ambiguous);
        Assert.Contains("repeated hour", problem);
    }

    [Fact]
    public void SpringForwardGap_IsAnInvalidTimeProblem()
    {
        Assert.False(Clock.TryToUtc(new DateTime(2026, 3, 8, 2, 30, 0), out _, out var problem, out var ambiguous));
        Assert.False(ambiguous);
        Assert.Contains("does not exist", problem);
    }
}
