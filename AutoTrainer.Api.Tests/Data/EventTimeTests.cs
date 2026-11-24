using AutoTrainer.Api.Data;
using Xunit;

namespace AutoTrainer.Api.Tests.Data;

public class EventTimeTests
{
    private static DateTime Ticks(long ms, long remainderTicks) =>
        new(DateTime.UnixEpoch.Ticks + ms * TimeSpan.TicksPerMillisecond + remainderTicks, DateTimeKind.Utc);

    [Theory]
    [InlineData(10, 4_999, 10)]    // below the half
    [InlineData(10, 5_001, 11)]    // above the half
    [InlineData(10, 5_000, 10)]    // exact half, even millisecond stays
    [InlineData(11, 5_000, 12)]    // exact half, odd millisecond rounds up to even
    [InlineData(999, 5_000, 1000)] // carry into the next second
    public void RoundToMilliseconds_RoundsHalfToEven(long ms, long remainder, long expectedMs)
    {
        var rounded = EventTime.RoundToMilliseconds(Ticks(ms, remainder));

        Assert.Equal(Ticks(expectedMs, 0), rounded);
        Assert.Equal(DateTimeKind.Utc, rounded.Kind);
    }

    // The file path converts the printed microseconds; the live path recovers them from When, Python's
    // seconds + micros / 1e6. Both must give the same millisecond. The old rounding of When * 1000 misses about one
    // exact half-millisecond tie in two hundred, so the set includes many ties.
    [Fact]
    public void FromEpoch_AgreesWithTheFilePath_AndDiffersFromNaiveRounding()
    {
        var random = new Random(20261124);
        var lo = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();
        var hi = new DateTimeOffset(2100, 1, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();

        var pairs = Enumerable.Range(0, 10_000).Select(_ => (random.NextInt64(lo, hi), (long)random.Next(0, 1_000_000)))
            .Concat(Enumerable.Range(0, 20_000).Select(_ => (random.NextInt64(lo, hi), random.Next(0, 1000) * 1000L + 500)))
            .ToList();

        var naiveDisagreements = 0;
        foreach (var (seconds, micros) in pairs)
        {
            var when = (double)seconds + micros / 1e6;
            var file = EventTime.RoundToMilliseconds(
                DateTime.UnixEpoch.AddTicks(seconds * TimeSpan.TicksPerSecond + micros * 10));

            Assert.Equal(file, EventTime.FromEpoch(when));

            var naive = DateTimeOffset.FromUnixTimeMilliseconds((long)Math.Round(when * 1000)).UtcDateTime;
            if (naive != file)
                naiveDisagreements++;
        }

        Assert.True(naiveDisagreements > 0, "the data set holds no tie that the old rounding gets wrong");
    }
}
